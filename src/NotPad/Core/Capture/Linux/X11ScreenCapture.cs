using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Linux;

/// <summary>X11 screen capture through <c>XGetImage</c> on the root window.</summary>
/// <remarks>
/// <para>
/// <b>The pixel format is read from the image, never assumed.</b> <c>XImage</c> reports
/// <c>bits_per_pixel</c> and the three channel masks, and they genuinely vary: 24-bit visuals
/// are still common, a remote X session can be big-endian, and some drivers report RGB where
/// others report BGR. Assuming BGRA and being wrong produces a screenshot with red and blue
/// swapped, which reads as a bug in whatever was being photographed.
/// </para>
/// <para>
/// <b>Wayland.</b> If <c>XOpenDisplay</c> fails while <c>WAYLAND_DISPLAY</c> is set, the reason
/// says so explicitly, because "cannot open display" is otherwise a mystifying message on a
/// machine with an obviously working screen. If it succeeds while <c>WAYLAND_DISPLAY</c> is also
/// set, this is XWayland: capture works for X11 clients and native Wayland windows may come out
/// black, which <see cref="IsLikelyXWayland"/> lets the UI warn about once.
/// </para>
/// <para>
/// Thread-affine, like every <see cref="IScreenCapture"/>: an Xlib <c>Display*</c> is not thread
/// safe and this class does not make it so.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class X11ScreenCapture : IScreenCapture
{
    private const byte OPAQUE_ALPHA = 0xFF;
    private const int LSB_FIRST = 0;

    private nint _display;
    private nuint _rootWindow;
    private string? _unsupportedReason;
    private bool _connectionAttempted;
    private bool _disposed;

    public bool IsSupported
    {
        get
        {
            EnsureConnectionAttempted();
            return _display != 0;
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

    public bool IsLikelyXWayland { get; private set; }

    /// <summary>
    /// How many X protocol errors this process has absorbed since start, across every X11 client
    /// in it — this capture backend, the hotkey backend and Avalonia's own backend alike.
    /// </summary>
    /// <remarks>
    /// The handler itself moved to <see cref="X11ErrorTrap"/> when the hotkey backend became a
    /// second X client: <c>XSetErrorHandler</c> is process-wide, and a grab issued before anything
    /// had probed capture used to run under Xlib's default handler, which calls <c>exit()</c>. This
    /// forwards rather than being deleted because it is the name the capture subsystem's own
    /// diagnostics use.
    /// </remarks>
    internal static long SuppressedX11ErrorCount => X11ErrorTrap.SuppressedErrorCount;

    /// <summary>
    /// Attempts the connection and reports whether it succeeded, without throwing. The factory
    /// calls this so that an unusable X session becomes an <see cref="UnsupportedScreenCapture"/>
    /// with a readable reason instead of a backend that fails on first use.
    /// </summary>
    internal bool TryConnect(out string? reason)
    {
        EnsureConnectionAttempted();
        reason = _unsupportedReason;
        return _display != 0;
    }

    public IReadOnlyList<CaptureDisplay> GetDisplays()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return IsSupported ? X11DisplayGeometry.Describe(_display) : [];
    }

    public CaptureRegion GetVirtualScreenBounds()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return IsSupported ? X11DisplayGeometry.GetVirtualScreenBounds(_display) : CaptureRegion.Empty;
    }

    public unsafe CapturedFrame Capture(CaptureRegion region)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!IsSupported)
        {
            throw new ScreenCaptureUnsupportedException(_unsupportedReason ?? "Screen capture is not available in this session.");
        }

        if (region.IsEmpty)
        {
            throw new ScreenCaptureException($"Cannot capture an empty region: {region.Width}x{region.Height}.");
        }

        var imagePointer = NativeMethodsX11.XGetImage(
            _display,
            _rootWindow,
            region.X,
            region.Y,
            (uint)region.Width,
            (uint)region.Height,
            NativeMethodsX11.AllPlanes,
            NativeMethodsX11.Z_PIXMAP);

        if (imagePointer == 0)
        {
            throw new ScreenCaptureException(
                $"XGetImage returned nothing for {region.Width.ToString(CultureInfo.InvariantCulture)}x{region.Height.ToString(CultureInfo.InvariantCulture)} "
                + $"at ({region.X.ToString(CultureInfo.InvariantCulture)}, {region.Y.ToString(CultureInfo.InvariantCulture)}).");
        }

        try
        {
            ref var image = ref Unsafe.AsRef<XImage>((void*)imagePointer);

            if (image.data == 0)
            {
                throw new ScreenCaptureException("XGetImage returned an image with no pixel data.");
            }

            CapturedFrame frame = new(image.width, image.height, image.width * CapturedFrame.BYTES_PER_PIXEL);

            try
            {
                ConvertToBgra(ref image, frame);
                return frame;
            }
            catch
            {
                // The pooled buffer goes back before the exception leaves, on every path.
                frame.Dispose();
                throw;
            }
        }
        finally
        {
            DestroyImage(imagePointer);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_display != 0)
        {
            NativeMethodsX11.XCloseDisplay(_display);
            _display = 0;
        }
    }

    /// <summary>
    /// Converts any <c>XImage</c> layout into tightly packed opaque BGRA32, using the channel
    /// masks the server reported rather than a guess.
    /// </summary>
    private static unsafe void ConvertToBgra(ref XImage image, CapturedFrame frame)
    {
        var redShift = GetMaskShift(image.red_mask);
        var greenShift = GetMaskShift(image.green_mask);
        var blueShift = GetMaskShift(image.blue_mask);

        var redMask = (uint)image.red_mask;
        var greenMask = (uint)image.green_mask;
        var blueMask = (uint)image.blue_mask;

        if (redMask == 0 || greenMask == 0 || blueMask == 0)
        {
            throw new ScreenCaptureException(
                $"XImage reported no usable channel masks (depth {image.depth.ToString(CultureInfo.InvariantCulture)}, "
                + $"{image.bits_per_pixel.ToString(CultureInfo.InvariantCulture)} bits per pixel).");
        }

        var bytesPerSourcePixel = image.bits_per_pixel / 8;
        if (bytesPerSourcePixel is not (3 or 4))
        {
            throw new ScreenCaptureException(
                $"Unsupported X11 pixel size: {image.bits_per_pixel.ToString(CultureInfo.InvariantCulture)} bits per pixel. "
                + "Only 24-bit and 32-bit visuals can be captured.");
        }

        if (image.bytes_per_line < image.width * bytesPerSourcePixel)
        {
            // The only XImage field this method took on trust. A stride shorter than one row
            // makes the read on the last row run past the end of the server's buffer, which is a
            // heap over-read of up to one row. A conforming server never reports one; this class's
            // own doc comment promises the format is read rather than assumed, and this closes the
            // one place it was not.
            throw new ScreenCaptureException(
                $"XImage reported a row stride of {image.bytes_per_line.ToString(CultureInfo.InvariantCulture)} for a "
                + $"{image.width.ToString(CultureInfo.InvariantCulture)}-pixel row at "
                + $"{image.bits_per_pixel.ToString(CultureInfo.InvariantCulture)} bits per pixel, which cannot be read.");
        }

        var swapBytes = image.byte_order != LSB_FIRST;
        var source = (byte*)image.data;

        fixed (byte* destinationStart = frame.Span)
        {
            for (var y = 0; y < frame.Height; y++)
            {
                var sourceRow = source + ((long)y * image.bytes_per_line);
                var destinationRow = destinationStart + ((long)y * frame.Stride);

                for (var x = 0; x < frame.Width; x++)
                {
                    var pixel = ReadPixel(sourceRow + ((long)x * bytesPerSourcePixel), bytesPerSourcePixel, swapBytes);

                    destinationRow[(x * CapturedFrame.BYTES_PER_PIXEL) + 0] = (byte)((pixel & blueMask) >> blueShift);
                    destinationRow[(x * CapturedFrame.BYTES_PER_PIXEL) + 1] = (byte)((pixel & greenMask) >> greenShift);
                    destinationRow[(x * CapturedFrame.BYTES_PER_PIXEL) + 2] = (byte)((pixel & redMask) >> redShift);

                    // X11 alpha is meaningless for a root-window grab, so it is forced opaque.
                    // Leaving it as read produces an image that is fully transparent in any
                    // viewer that honours the channel.
                    destinationRow[(x * CapturedFrame.BYTES_PER_PIXEL) + 3] = OPAQUE_ALPHA;
                }
            }
        }
    }

    private static unsafe uint ReadPixel(byte* pixel, int bytesPerPixel, bool swapBytes)
    {
        uint value = bytesPerPixel == 4
            ? (uint)(pixel[0] | (pixel[1] << 8) | (pixel[2] << 16) | (pixel[3] << 24))
            : (uint)(pixel[0] | (pixel[1] << 8) | (pixel[2] << 16));

        if (!swapBytes)
        {
            return value;
        }

        // An MSB-first server writes each pixel big-endian. Reversing the bytes that were
        // actually present puts the channels back where the masks expect them.
        return bytesPerPixel == 4
            ? BinaryPrimitives.ReverseEndianness(value)
            : (uint)(pixel[2] | (pixel[1] << 8) | (pixel[0] << 16));
    }

    /// <summary>Trailing-zero count of a channel mask: how far right the channel has to shift.</summary>
    private static int GetMaskShift(nuint mask)
    {
        var value = (uint)mask;
        if (value == 0)
        {
            return 0;
        }

        var shift = 0;
        while ((value & 1) == 0)
        {
            value >>= 1;
            shift++;
        }

        // An 8-bit channel in a 10-bit-per-channel visual would otherwise be read from the wrong
        // end; taking the high 8 bits of a wider channel is the correct downconversion.
        var width = 0;
        while ((value & 1) != 0)
        {
            value >>= 1;
            width++;
        }

        return width > 8 ? shift + (width - 8) : shift;
    }

    private static unsafe void DestroyImage(nint imagePointer)
    {
        ref var image = ref Unsafe.AsRef<XImage>((void*)imagePointer);
        var destroy = image.f.destroy_image;

        if (destroy != 0)
        {
            ((delegate* unmanaged[Cdecl]<nint, int>)destroy)(imagePointer);
            return;
        }

        // No function table, which should not happen for an image from XGetImage. Freeing both
        // allocations is what the default destroy_image does, so this loses nothing.
        if (image.data != 0)
        {
            NativeMethodsX11.XFree(image.data);
        }

        NativeMethodsX11.XFree(imagePointer);
    }

    private void EnsureConnectionAttempted()
    {
        if (_connectionAttempted)
        {
            return;
        }

        _connectionAttempted = true;

        var waylandDisplay = Environment.GetEnvironmentVariable(NativeMethodsX11.WAYLAND_DISPLAY_ENVIRONMENT_VARIABLE);
        var x11Display = Environment.GetEnvironmentVariable(NativeMethodsX11.DISPLAY_ENVIRONMENT_VARIABLE);

        if (string.IsNullOrEmpty(x11Display))
        {
            _unsupportedReason = string.IsNullOrEmpty(waylandDisplay)
                ? "There is no X11 display to capture ($DISPLAY is not set)."
                : "This is a Wayland session with no XWayland server, which cannot be captured. "
                  + "Screenshots and recordings need X11 or XWayland.";
            return;
        }

        try
        {
            // Before the first request on this connection: Xlib's default error handler calls
            // exit(), and the trap is what turns a protocol error into a counted, survivable one.
            X11ErrorTrap.EnsureInstalled();

            _display = NativeMethodsX11.XOpenDisplay(null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _unsupportedReason =
                "The X11 client library (libX11.so.6) is not installed, so screen capture is unavailable. "
                + $"({ex.GetType().Name})";
            return;
        }

        if (_display == 0)
        {
            _unsupportedReason = string.IsNullOrEmpty(waylandDisplay)
                ? $"Could not open the X11 display '{x11Display}'."
                : $"Could not open the X11 display '{x11Display}'. This looks like a Wayland session without XWayland.";
            return;
        }

        _rootWindow = NativeMethodsX11.XDefaultRootWindow(_display);
        IsLikelyXWayland = !string.IsNullOrEmpty(waylandDisplay);
    }
}
