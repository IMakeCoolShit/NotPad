using System.Globalization;
using System.Runtime.Versioning;
using NotPad.Core.Imaging;
using Tmds.DBus.Protocol;

namespace NotPad.Core.Capture.Linux;

/// <summary>
/// Native Wayland screen capture: screenshots through the XDG Screenshot portal, recordings
/// through the XDG ScreenCast portal and PipeWire.
/// </summary>
/// <remarks>
/// <para>
/// <b>This exists because the X11 backend cannot see a Wayland window.</b> Under XWayland,
/// <c>XGetImage</c> on the root window returns the X server's own contents, which contain the X11
/// clients and nothing else — so a screenshot of a native Wayland application, which today is most
/// of them, comes out black. That is not a bug that can be fixed inside the X11 path; a Wayland
/// compositor does not let one client read another's pixels at all. The portal exists precisely to
/// broker that: it asks the user, and the compositor then hands over the frames.
/// </para>
/// <para>
/// <b>Geometry comes from XWayland and pixels come from the portal, and that combination is
/// deliberate.</b> The portal will not describe the monitor layout without first opening a screen
/// cast and asking permission, which is far too much to do in order to populate a menu. XWayland
/// mirrors the compositor's real monitor rectangles, and reading rectangles is not reading pixels,
/// so the limitation that makes X11 capture useless here does not apply. A session with no
/// XWayland simply offers no per-monitor choice; everything else still works.
/// </para>
/// <para>
/// <b><see cref="IsLikelyXWayland"/> is false even though this only ever runs on a Wayland
/// session.</b> That flag means "capture is going through XWayland and may therefore produce black
/// frames", which is exactly what this class exists to stop being true. It stays true for the X11
/// backend, which is still what a Wayland session falls back to when there is no portal.
/// </para>
/// <para>
/// Thread-affine like every <see cref="IScreenCapture"/>: the D-Bus connection, the screen cast
/// session and the GStreamer child process are created, used and disposed on one thread.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class WaylandPortalScreenCapture : IScreenCapture
{
    private const string SCREENSHOT_FILE_PREFIX = "notpad-screenshot-";

    /// <summary>
    /// The last screen size seen in this process, packed as width in the high 32 bits.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Static because it is the only geometry a session with no XWayland has, and the instance
    /// that learns it — a screenshot — is not the instance that needs it, which is the recording
    /// created seconds later. Packing both halves into one <c>long</c> makes the read and the write
    /// single interlocked operations, so a reader can never see a width from one monitor layout
    /// paired with a height from another.
    /// </para>
    /// <para>
    /// It is a cache, never an authority: when XWayland is present its geometry always wins.
    /// </para>
    /// </remarks>
    private static long _cachedScreenSize;

    private readonly CaptureIntent _intent;
    private readonly IImageCodec _codec;
    private readonly IScreenCastTokenStore _tokens;
    private readonly ILogSink _log;

    private XdgPortalClient? _portal;
    private ScreenshotTool? _fallbackTool;
    private string? _fallbackToolPath;
    private nint _x11Display;

    private WaylandScreenCastSession? _screenCast;
    private PipeWireFrameSource? _frames;

    private string? _unsupportedReason;
    private bool _connectionAttempted;
    private bool _disposed;

    internal WaylandPortalScreenCapture(
        CaptureIntent intent, IImageCodec codec, IScreenCastTokenStore tokens, ILogSink log)
    {
        _intent = intent;
        _codec = codec;
        _tokens = tokens;
        _log = log;
    }

    public bool IsSupported
    {
        get
        {
            EnsureConnectionAttempted();
            return _unsupportedReason == null;
        }
    }

    public string? UnsupportedReason
    {
        get
        {
            EnsureConnectionAttempted();
            return _unsupportedReason;
        }
    }

    /// <summary>Always false: this backend is what makes XWayland's black frames unnecessary.</summary>
    public bool IsLikelyXWayland => false;

    /// <summary>
    /// Probes the portal and reports whether this session can be captured, without throwing.
    /// </summary>
    /// <remarks>
    /// The factory calls this so that a Wayland session with no portal becomes a fall back to the
    /// X11 backend rather than a backend that fails on first use.
    /// </remarks>
    internal bool TryConnect(out string? reason)
    {
        EnsureConnectionAttempted();
        reason = _unsupportedReason;

        return _unsupportedReason == null;
    }

    public IReadOnlyList<CaptureDisplay> GetDisplays()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // No XWayland means no monitor rectangles, and inventing one entry called "the whole
        // screen" would duplicate the "All displays" item the menu already has. An empty list is
        // the honest answer: the portal's own picker chooses the monitor on those sessions.
        return IsSupported && _x11Display != 0 ? X11DisplayGeometry.Describe(_x11Display) : [];
    }

    public CaptureRegion GetVirtualScreenBounds()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!IsSupported)
        {
            return CaptureRegion.Empty;
        }

        if (_x11Display != 0)
        {
            return X11DisplayGeometry.GetVirtualScreenBounds(_x11Display);
        }

        var cached = ReadCachedScreenSize();

        if (cached != null)
        {
            return new CaptureRegion(0, 0, cached.Value.Width, cached.Value.Height);
        }

        if (_intent != CaptureIntent.Recording)
        {
            // A screenshot can be taken without knowing the size first: the portal returns an
            // image of the whole screen and Capture treats an empty region as "all of it".
            return CaptureRegion.Empty;
        }

        // A recording cannot. The .nxrec header declares the frame size before the first frame
        // exists, so the screen cast is opened now — the same session the frames will come from,
        // so the user is asked at most once.
        var session = EnsureScreenCast();

        if (!session.HasKnownSize)
        {
            throw new ScreenCaptureException(
                "The desktop portal did not say how large the shared screen is, so a recording cannot be started. "
                + "Running an X server alongside the compositor (XWayland) lets the screen size be read instead.");
        }

        CacheScreenSize(session.Width, session.Height);

        return new CaptureRegion(0, 0, session.Width, session.Height);
    }

    public CapturedFrame Capture(CaptureRegion region)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!IsSupported)
        {
            throw new ScreenCaptureUnsupportedException(
                _unsupportedReason ?? "Screen capture is not available in this session.");
        }

        return _intent == CaptureIntent.Recording ? CaptureFromScreenCast(region) : CaptureScreenshot(region);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Innermost first: the pipeline reads the descriptor the session owns, and the session
        // lives on the connection the portal client owns.
        _frames?.Dispose();
        _frames = null;

        _screenCast?.Dispose();
        _screenCast = null;

        _portal?.Dispose();
        _portal = null;

        if (_x11Display != 0)
        {
            NativeMethodsX11.XCloseDisplay(_x11Display);
            _x11Display = 0;
        }
    }

    private void EnsureConnectionAttempted()
    {
        if (_connectionAttempted)
        {
            return;
        }

        _connectionAttempted = true;

        _portal = XdgPortalClient.TryConnect(_log, out var portalReason);

        var found = ScreenshotTools.FindFirstAvailable(
            Environment.GetEnvironmentVariable(ScreenshotTools.PATH_ENVIRONMENT_VARIABLE),
            ScreenshotTools.IsExecutableFile);

        if (found != null)
        {
            _fallbackTool = found.Value.Tool;
            _fallbackToolPath = found.Value.ExecutablePath;
        }

        _unsupportedReason = WaylandCaptureSupport.DescribeUnsupported(
            _portal != null, portalReason, _intent, _fallbackTool?.FileName);

        if (_unsupportedReason == null)
        {
            OpenXWaylandGeometry();
        }

        _log.Info(
            $"WaylandPortalScreenCapture - probed - Intent={_intent} Portal={(_portal != null).ToString(CultureInfo.InvariantCulture)} "
            + $"FallbackTool={_fallbackTool?.FileName ?? "none"} "
            + $"XWaylandGeometry={(_x11Display != 0).ToString(CultureInfo.InvariantCulture)} "
            + $"Supported={(_unsupportedReason == null).ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// Opens a read-only X11 connection for the monitor layout, if there is an X server to ask.
    /// </summary>
    /// <remarks>
    /// Failure is silent and expected: a session with no XWayland has no <c>$DISPLAY</c>, and the
    /// only consequence is that the Capture menu offers no per-monitor choice. Nothing is captured
    /// through this connection.
    /// </remarks>
    private void OpenXWaylandGeometry()
    {
        var displayVariable = Environment.GetEnvironmentVariable(NativeMethodsX11.DISPLAY_ENVIRONMENT_VARIABLE);

        if (string.IsNullOrEmpty(displayVariable))
        {
            return;
        }

        try
        {
            // Xlib's default error handler calls exit(). Installing the trap before the first
            // request is what stops a protocol error here from taking the whole application down.
            X11ErrorTrap.EnsureInstalled();

            _x11Display = NativeMethodsX11.XOpenDisplay(null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _log.Info(
                $"WaylandPortalScreenCapture - no libX11, so no per-monitor choice on this session - {ex.GetType().Name}");
        }
    }

    private CapturedFrame CaptureFromScreenCast(CaptureRegion region)
    {
        var frames = EnsureFrameSource(region);

        CapturedFrame frame = new(frames.Width, frames.Height, frames.Width * CapturedFrame.BYTES_PER_PIXEL);

        try
        {
            frames.CopyLatestFrameInto(frame);
            return frame;
        }
        catch
        {
            // The pooled buffer goes back before the exception leaves, on every path.
            frame.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The running pipeline, starting it on the first frame at the size the recording declared.
    /// </summary>
    /// <remarks>
    /// The size is fixed here and never changes: it is what the <c>.nxrec</c> header already says,
    /// and the pipeline scales whatever the compositor sends to match. A stream that renegotiates
    /// mid-recording therefore cannot produce frames the player is unable to lay out.
    /// </remarks>
    private PipeWireFrameSource EnsureFrameSource(CaptureRegion region)
    {
        if (_frames != null)
        {
            return _frames;
        }

        var session = EnsureScreenCast();

        var width = region.IsEmpty ? session.Width : region.Width;
        var height = region.IsEmpty ? session.Height : region.Height;

        if (width <= 0 || height <= 0)
        {
            throw new ScreenCaptureException(
                "The size of the shared screen is not known, so a recording cannot be started.");
        }

        _frames = PipeWireFrameSource.Start(
            session.NodeId, session.PipeWireFileDescriptor, width, height, _log);

        CacheScreenSize(session.Width, session.Height);

        return _frames;
    }

    private WaylandScreenCastSession EnsureScreenCast()
    {
        if (_screenCast != null)
        {
            return _screenCast;
        }

        if (_portal == null)
        {
            throw new ScreenCaptureUnsupportedException(
                _unsupportedReason ?? "Recording a Wayland session needs the XDG desktop portal.");
        }

        _screenCast = WaylandScreenCastSession.Open(_portal, _tokens, _log, CancellationToken.None);

        return _screenCast;
    }

    private CapturedFrame CaptureScreenshot(CaptureRegion region)
    {
        var path = TakeScreenshotToFile();

        try
        {
            var encoded = File.ReadAllBytes(path);

            using var decoded = _codec.Decode(encoded);

            CacheScreenSize(decoded.Width, decoded.Height);

            return CropToFrame(decoded, region);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ScreenCaptureException(
                $"The screenshot was taken but could not be read back from {path}: {ex.Message}", ex);
        }
        catch (ImageDecodeException ex)
        {
            throw new ScreenCaptureException(
                "The screenshot the desktop produced is not a readable image, so it cannot be attached.", ex);
        }
        finally
        {
            DeleteQuietly(path);
        }
    }

    /// <summary>
    /// Produces a screenshot file, through the portal when there is one and a command-line tool
    /// otherwise.
    /// </summary>
    /// <remarks>
    /// The caller deletes whatever comes back, including the file the portal wrote for itself.
    /// Leaving a picture of the user's screen on disk under a name they never chose, in a directory
    /// they will not think to look in, is not this application's to do.
    /// </remarks>
    private string TakeScreenshotToFile()
    {
        if (_portal != null)
        {
            try
            {
                return TakePortalScreenshot();
            }
            catch (ScreenCaptureCancelledException)
            {
                // The user said no. A command-line tool would take the shot they just refused.
                throw;
            }
            catch (Exception ex) when (ex is ScreenCaptureException or DBusExceptionBase)
            {
                if (_fallbackTool == null || _fallbackToolPath == null)
                {
                    throw;
                }

                _log.Warn(
                    $"WaylandPortalScreenCapture - the Screenshot portal failed, falling back to "
                    + $"{_fallbackTool.FileName} - {ex.GetType().Name}: {ex.Message}");
            }
        }

        if (_fallbackTool == null || _fallbackToolPath == null)
        {
            throw new ScreenCaptureException(ScreenshotTools.DescribeMissingTools());
        }

        var temporaryPath = Path.Combine(
            Path.GetTempPath(),
            $"{SCREENSHOT_FILE_PREFIX}{Guid.NewGuid():N}{AppConstants.PNG_EXTENSION}");

        ScreenshotTools.Run(_fallbackTool, _fallbackToolPath, temporaryPath, _log);

        return temporaryPath;
    }

    private string TakePortalScreenshot()
    {
        Dictionary<string, VariantValue> options = new(StringComparer.Ordinal)
        {
            // Interactive means "let the user pick a region first", which would put a selection UI
            // in front of a shortcut whose whole point is that it does not interrupt.
            [PortalNames.INTERACTIVE_OPTION] = VariantValue.Bool(false)
        };

        var response = _portal!.CallWithRequestAsync(
            PortalNames.SCREENSHOT_INTERFACE,
            PortalNames.SCREENSHOT_METHOD,
            "sa{sv}",
            static (ref MessageWriter writer) => writer.WriteString(string.Empty),
            options,
            CancellationToken.None).GetAwaiter().GetResult();

        if (response.WasCancelled)
        {
            throw new ScreenCaptureCancelledException(
                "The screenshot request was cancelled, so nothing was captured.");
        }

        if (!response.IsSuccess)
        {
            throw new ScreenCaptureException(
                "The desktop portal refused the screenshot (response code "
                + $"{response.Code.ToString(CultureInfo.InvariantCulture)}). Check that screenshots are permitted "
                + "for this application in your desktop's privacy settings.");
        }

        var uri = PortalValues.TryGetString(response.Results, PortalNames.URI_RESULT)
            ?? throw new ScreenCaptureException(
                "The desktop portal reported a successful screenshot but did not say where it wrote it.");

        return PortalValues.ResolveFileUri(uri);
    }

    /// <summary>Copies the requested part of a decoded screenshot into a pooled BGRA frame.</summary>
    private CapturedFrame CropToFrame(DecodedImage decoded, CaptureRegion region)
    {
        var crop = WaylandCaptureSupport.ScaleRegionToImage(
            region, ResolveVirtualBounds(decoded), decoded.Width, decoded.Height);

        if (crop.IsEmpty)
        {
            if (!region.IsEmpty)
            {
                _log.Warn(
                    $"WaylandPortalScreenCapture - the requested region is not inside the screenshot, capturing all "
                    + $"of it - Region={region.Width.ToString(CultureInfo.InvariantCulture)}x{region.Height.ToString(CultureInfo.InvariantCulture)} "
                    + $"Image={decoded.Width.ToString(CultureInfo.InvariantCulture)}x{decoded.Height.ToString(CultureInfo.InvariantCulture)}");
            }

            crop = new CaptureRegion(0, 0, decoded.Width, decoded.Height);
        }

        CapturedFrame frame = new(crop.Width, crop.Height, crop.Width * CapturedFrame.BYTES_PER_PIXEL);

        try
        {
            var source = decoded.Bgra;
            var destination = frame.Span;
            var rowBytes = crop.Width * CapturedFrame.BYTES_PER_PIXEL;

            for (var row = 0; row < crop.Height; row++)
            {
                var sourceOffset = ((crop.Y + row) * decoded.Stride) + (crop.X * CapturedFrame.BYTES_PER_PIXEL);

                source.AsSpan(sourceOffset, rowBytes).CopyTo(destination.Slice(row * frame.Stride, rowBytes));
            }

            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The coordinate space the requested region is expressed in: XWayland's layout when there is
    /// one, and otherwise the image itself.
    /// </summary>
    private CaptureRegion ResolveVirtualBounds(DecodedImage decoded) =>
        _x11Display != 0
            ? X11DisplayGeometry.GetVirtualScreenBounds(_x11Display)
            : new CaptureRegion(0, 0, decoded.Width, decoded.Height);

    private void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The portal may have written into a read-only document-portal mount. Leaving one file
            // behind is not worth failing a screenshot the user already has.
            _log.Warn($"WaylandPortalScreenCapture - the temporary screenshot could not be deleted - {ex.GetType().Name}");
        }
    }

    private static void CacheScreenSize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return;
        }

        Interlocked.Exchange(ref _cachedScreenSize, ((long)width << 32) | (uint)height);
    }

    private static (int Width, int Height)? ReadCachedScreenSize()
    {
        var packed = Interlocked.Read(ref _cachedScreenSize);

        return packed == 0 ? null : ((int)(packed >> 32), (int)(packed & 0xFFFFFFFF));
    }
}
