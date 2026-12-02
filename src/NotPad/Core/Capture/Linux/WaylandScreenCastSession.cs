using System.Globalization;
using System.Runtime.Versioning;
using Tmds.DBus.Protocol;

namespace NotPad.Core.Capture.Linux;

/// <summary>
/// A live XDG ScreenCast session: the user's permission, the PipeWire node the compositor is
/// publishing frames on, and the file descriptor that reaches it.
/// </summary>
/// <remarks>
/// <para>
/// <b>This is the only way to record a Wayland session.</b> A Wayland compositor does not let a
/// client read other clients' pixels, by design — which is why the X11 backend produces black
/// frames for native Wayland windows even when XWayland is running. The portal asks the user
/// instead, and the compositor then publishes the frames on a PipeWire node.
/// </para>
/// <para>
/// <b>The four calls are a fixed sequence and each depends on the last.</b>
/// <c>CreateSession</c> makes the session object; <c>SelectSources</c> says what is wanted and is
/// what triggers the picker; <c>Start</c> is what the user approves and is what returns the node
/// and, with <c>persist_mode</c>, the token that skips the picker next time;
/// <c>OpenPipeWireRemote</c> hands over the descriptor. Nothing may be reordered and nothing may
/// be skipped.
/// </para>
/// <para>
/// <b>A stored restore token is retried exactly once.</b> A token goes stale when the monitor it
/// referred to is unplugged or the portal's permission store is reset, and the portal's answer to
/// a stale token differs by backend — an error reply on one, a non-success response on another.
/// Rather than enumerate those, a first attempt that fails for any reason other than the user
/// pressing Cancel is retried once with no token, which is the same thing a first-ever recording
/// does.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class WaylandScreenCastSession : IDisposable
{
    private const string SESSION_HANDLE_TOKEN_PREFIX = "notpad_session_";

    private readonly XdgPortalClient _client;
    private readonly ILogSink _log;
    private readonly string _sessionHandle;

    private int _pipeWireFileDescriptor;
    private bool _disposed;

    private WaylandScreenCastSession(
        XdgPortalClient client,
        string sessionHandle,
        uint nodeId,
        int width,
        int height,
        int pipeWireFileDescriptor,
        ILogSink log)
    {
        _client = client;
        _sessionHandle = sessionHandle;
        _log = log;
        _pipeWireFileDescriptor = pipeWireFileDescriptor;

        NodeId = nodeId;
        Width = width;
        Height = height;
    }

    /// <summary>The PipeWire node the compositor publishes this stream's frames on.</summary>
    public uint NodeId { get; }

    /// <summary>The stream's width in pixels, or 0 when the portal did not report a size.</summary>
    public int Width { get; }

    /// <summary>The stream's height in pixels, or 0 when the portal did not report a size.</summary>
    public int Height { get; }

    /// <summary>The PipeWire connection descriptor. Owned here; do not close it elsewhere.</summary>
    public int PipeWireFileDescriptor => _pipeWireFileDescriptor;

    /// <summary>True when the portal told us the exact pixel size of the stream.</summary>
    public bool HasKnownSize => Width > 0 && Height > 0;

    /// <summary>
    /// Runs the whole portal sequence and returns a session ready to be read from.
    /// </summary>
    /// <exception cref="ScreenCaptureException">
    /// The user cancelled, the portal refused, or it answered in a shape that has no stream in it.
    /// Every message is a sentence the user can act on.
    /// </exception>
    internal static WaylandScreenCastSession Open(
        XdgPortalClient client, IScreenCastTokenStore tokens, ILogSink log, CancellationToken cancellationToken) =>
        OpenAsync(client, tokens, log, cancellationToken).GetAwaiter().GetResult();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // The descriptor first: it is what keeps the compositor's "your screen is being shared"
        // indicator lit, and leaving it open after the recording has stopped is alarming in a way
        // a leaked session object is not.
        NativeMethodsPosix.CloseIfOpen(ref _pipeWireFileDescriptor);

        _client.CloseSession(_sessionHandle);
    }

    private static async Task<WaylandScreenCastSession> OpenAsync(
        XdgPortalClient client, IScreenCastTokenStore tokens, ILogSink log, CancellationToken cancellationToken)
    {
        var version = await client.TryGetUInt32PropertyAsync(
            PortalNames.SCREEN_CAST_INTERFACE, PortalNames.VERSION_PROPERTY) ?? 1u;

        var cursorModes = await client.TryGetUInt32PropertyAsync(
            PortalNames.SCREEN_CAST_INTERFACE, PortalNames.AVAILABLE_CURSOR_MODES_PROPERTY) ?? 0u;

        var sourceTypes = await client.TryGetUInt32PropertyAsync(
            PortalNames.SCREEN_CAST_INTERFACE, PortalNames.AVAILABLE_SOURCE_TYPES_PROPERTY)
            ?? PortalNames.SOURCE_TYPE_MONITOR;

        var supportsPersistence = version >= PortalNames.SCREEN_CAST_PERSIST_MODE_VERSION;
        var storedToken = supportsPersistence ? tokens.Read() : null;

        log.Info(
            $"WaylandScreenCastSession - portal capabilities - Version={version.ToString(CultureInfo.InvariantCulture)} "
            + $"CursorModes={cursorModes.ToString(CultureInfo.InvariantCulture)} "
            + $"SourceTypes={sourceTypes.ToString(CultureInfo.InvariantCulture)} "
            + $"HasStoredToken={(storedToken != null).ToString(CultureInfo.InvariantCulture)}");

        try
        {
            return await OpenOnceAsync(
                client, tokens, log, version, cursorModes, sourceTypes, storedToken, cancellationToken);
        }
        catch (ScreenCaptureCancelledException)
        {
            // The user pressed Cancel. Retrying would put the same dialog back in front of them.
            throw;
        }
        catch (Exception ex) when (storedToken != null && ex is ScreenCaptureException or DBusExceptionBase)
        {
            log.Warn(
                $"WaylandScreenCastSession - the stored restore token was rejected, asking the user again - "
                + $"{ex.GetType().Name}: {ex.Message}");

            tokens.Write(null);

            return await OpenOnceAsync(
                client, tokens, log, version, cursorModes, sourceTypes, restoreToken: null, cancellationToken);
        }
    }

    private static async Task<WaylandScreenCastSession> OpenOnceAsync(
        XdgPortalClient client,
        IScreenCastTokenStore tokens,
        ILogSink log,
        uint version,
        uint cursorModes,
        uint sourceTypes,
        string? restoreToken,
        CancellationToken cancellationToken)
    {
        var sessionHandle = await CreateSessionAsync(client, cancellationToken);

        var opened = false;

        try
        {
            await SelectSourcesAsync(
                client, sessionHandle, version, cursorModes, sourceTypes, restoreToken, cancellationToken);

            var started = await StartAsync(client, sessionHandle, cancellationToken);

            if (started.RestoreToken != null)
            {
                tokens.Write(started.RestoreToken);
            }

            var fileDescriptor = await OpenPipeWireRemoteAsync(client, sessionHandle);

            log.Info(
                $"WaylandScreenCastSession - started - Node={started.NodeId.ToString(CultureInfo.InvariantCulture)} "
                + $"Size={started.Width.ToString(CultureInfo.InvariantCulture)}x{started.Height.ToString(CultureInfo.InvariantCulture)} "
                + $"StoredToken={(started.RestoreToken != null).ToString(CultureInfo.InvariantCulture)}");

            opened = true;

            return new WaylandScreenCastSession(
                client, sessionHandle, started.NodeId, started.Width, started.Height, fileDescriptor, log);
        }
        finally
        {
            if (!opened)
            {
                // The session object exists on the portal side even though nothing came of it.
                // Leaving it would hold the compositor's capture machinery open until this process
                // exits.
                client.CloseSession(sessionHandle);
            }
        }
    }

    private static async Task<string> CreateSessionAsync(XdgPortalClient client, CancellationToken cancellationToken)
    {
        Dictionary<string, VariantValue> options = new(StringComparer.Ordinal)
        {
            [PortalNames.SESSION_HANDLE_TOKEN_OPTION] = SESSION_HANDLE_TOKEN_PREFIX + client.NextHandleToken()
        };

        var response = await client.CallWithRequestAsync(
            PortalNames.SCREEN_CAST_INTERFACE,
            PortalNames.CREATE_SESSION_METHOD,
            "a{sv}",
            static (ref MessageWriter writer) => { },
            options,
            cancellationToken);

        ThrowIfNotSuccessful(response, PortalNames.CREATE_SESSION_METHOD);

        return PortalValues.TryGetString(response.Results, PortalNames.SESSION_HANDLE_RESULT)
            ?? throw new ScreenCaptureException(
                "The desktop portal created a screen cast session but did not say which one, so recording cannot "
                + "start. This is a bug in the portal backend for your desktop.");
    }

    private static async Task SelectSourcesAsync(
        XdgPortalClient client,
        string sessionHandle,
        uint version,
        uint cursorModes,
        uint sourceTypes,
        string? restoreToken,
        CancellationToken cancellationToken)
    {
        Dictionary<string, VariantValue> options = new(StringComparer.Ordinal)
        {
            [PortalNames.TYPES_OPTION] = VariantValue.UInt32(ChooseSourceType(sourceTypes)),
            [PortalNames.MULTIPLE_OPTION] = VariantValue.Bool(false)
        };

        var cursorMode = ChooseCursorMode(cursorModes);

        if (cursorMode != null)
        {
            options[PortalNames.CURSOR_MODE_OPTION] = VariantValue.UInt32(cursorMode.Value);
        }

        if (version >= PortalNames.SCREEN_CAST_PERSIST_MODE_VERSION)
        {
            options[PortalNames.PERSIST_MODE_OPTION] = VariantValue.UInt32(PortalNames.PERSIST_MODE_PERSISTENT);

            if (restoreToken != null)
            {
                options[PortalNames.RESTORE_TOKEN_OPTION] = VariantValue.String(restoreToken);
            }
        }

        var response = await client.CallWithRequestAsync(
            PortalNames.SCREEN_CAST_INTERFACE,
            PortalNames.SELECT_SOURCES_METHOD,
            "oa{sv}",
            (ref MessageWriter writer) => writer.WriteObjectPath(sessionHandle),
            options,
            cancellationToken);

        ThrowIfNotSuccessful(response, PortalNames.SELECT_SOURCES_METHOD);
    }

    private static async Task<StartedStream> StartAsync(
        XdgPortalClient client, string sessionHandle, CancellationToken cancellationToken)
    {
        Dictionary<string, VariantValue> options = new(StringComparer.Ordinal);

        var response = await client.CallWithRequestAsync(
            PortalNames.SCREEN_CAST_INTERFACE,
            PortalNames.START_METHOD,
            "osa{sv}",
            (ref MessageWriter writer) =>
            {
                writer.WriteObjectPath(sessionHandle);

                // The parent window identifier. Empty means "no parent", which is correct here:
                // the shell window is hidden for the capture and a modal parented to a hidden
                // window is a dialog the user cannot see.
                writer.WriteString(string.Empty);
            },
            options,
            cancellationToken);

        ThrowIfNotSuccessful(response, PortalNames.START_METHOD);

        return ReadFirstStream(response);
    }

    private static async Task<int> OpenPipeWireRemoteAsync(XdgPortalClient client, string sessionHandle)
    {
        var descriptor = await client.CallDirectAsync(
            PortalNames.SCREEN_CAST_INTERFACE,
            PortalNames.OPEN_PIPE_WIRE_REMOTE_METHOD,
            "oa{sv}",
            (ref MessageWriter writer) =>
            {
                writer.WriteObjectPath(sessionHandle);
                writer.WriteDictionary(new Dictionary<string, VariantValue>(StringComparer.Ordinal));
            },
            static (Message message, object? state) =>
            {
                var reader = message.GetBodyReader();

                // The message owns the descriptor and closes it as soon as this reader returns, so
                // it is duplicated here rather than remembered. See NativeMethodsPosix.
                return NativeMethodsPosix.Dup((int)reader.ReadHandleRaw());
            });

        return descriptor == NativeMethodsPosix.INVALID_DESCRIPTOR
            ? throw new ScreenCaptureException(
                "The desktop portal approved the recording but the PipeWire connection could not be duplicated, "
                + "so no frames can be read.")
            : descriptor;
    }

    /// <summary>The first stream in the <c>Start</c> results, with its node id and pixel size.</summary>
    /// <remarks>
    /// One stream, because <c>SelectSources</c> asked for exactly one monitor. A backend that
    /// returns several anyway is honoured by taking the first, which is the one the user picked.
    /// </remarks>
    private static StartedStream ReadFirstStream(PortalResponse response)
    {
        var streams = response.TryGetResult(PortalNames.STREAMS_RESULT);

        if (streams == null)
        {
            throw new ScreenCaptureException(
                "The desktop portal approved the recording but sent no video stream, so there is nothing to record.");
        }

        var unwrapped = PortalValues.Unwrap(streams.Value);

        if (unwrapped.Type != VariantValueType.Array || unwrapped.Count == 0)
        {
            throw new ScreenCaptureException(
                "The desktop portal approved the recording but sent an empty list of streams, so there is nothing "
                + "to record. Try selecting a monitor rather than a window.");
        }

        var stream = PortalValues.Unwrap(unwrapped.GetItem(0));

        if (stream.Type != VariantValueType.Struct || stream.Count < 2)
        {
            throw new ScreenCaptureException(
                "The desktop portal described its video stream in a shape this application does not understand. "
                + "This is a bug in the portal backend for your desktop.");
        }

        var nodeId = PortalValues.Unwrap(stream.GetItem(0)).GetUInt32();
        var properties = PortalValues.Unwrap(stream.GetItem(1)).GetDictionary<string, VariantValue>();
        var size = PortalValues.TryGetIntPair(properties, PortalNames.SIZE_STREAM_PROPERTY);

        return new StartedStream(
            nodeId,
            size?.First ?? 0,
            size?.Second ?? 0,
            PortalValues.TryGetString(response.Results, PortalNames.RESTORE_TOKEN_RESULT));
    }

    /// <summary>Monitor if the portal offers it, otherwise whatever it does offer.</summary>
    /// <remarks>
    /// Asking for a source type the backend does not advertise makes some backends refuse the
    /// whole call rather than narrow it, so the request is intersected with what was advertised.
    /// </remarks>
    private static uint ChooseSourceType(uint availableSourceTypes) =>
        (availableSourceTypes & PortalNames.SOURCE_TYPE_MONITOR) != 0 || availableSourceTypes == 0
            ? PortalNames.SOURCE_TYPE_MONITOR
            : availableSourceTypes;

    /// <summary>
    /// The pointer drawn into the frames when the portal can do it, hidden when it can only do
    /// that, and unspecified when it advertised nothing.
    /// </summary>
    /// <remarks>
    /// A recording made for a bug report is very often a recording of where the pointer went, so
    /// embedded is worth asking for. The <c>metadata</c> mode is deliberately not used: it sends
    /// the pointer position out of band for the client to draw, and this application has no
    /// compositor of its own to draw it with.
    /// </remarks>
    private static uint? ChooseCursorMode(uint availableCursorModes)
    {
        if ((availableCursorModes & PortalNames.CURSOR_MODE_EMBEDDED) != 0)
        {
            return PortalNames.CURSOR_MODE_EMBEDDED;
        }

        return (availableCursorModes & PortalNames.CURSOR_MODE_HIDDEN) != 0
            ? PortalNames.CURSOR_MODE_HIDDEN
            : null;
    }

    private static void ThrowIfNotSuccessful(PortalResponse response, string member)
    {
        if (response.IsSuccess)
        {
            return;
        }

        if (response.WasCancelled)
        {
            throw new ScreenCaptureCancelledException(
                "The screen-share request was cancelled, so nothing was recorded. Start the recording again and "
                + "choose a monitor to share.");
        }

        // Naming the step matters. A refusal at SelectSources is normally a permission or a
        // configuration problem; a refusal at Start is normally the compositor itself being unable
        // to hand over frames for this output, which is a different thing for the user to chase.
        var advice = string.Equals(member, PortalNames.START_METHOD, StringComparison.Ordinal)
            ? "Your compositor could not start sharing the screen. This usually means it cannot capture the "
              + "selected output — a headless or software-rendered session is the common case."
            : "Check that a portal backend for your desktop is installed (xdg-desktop-portal-gnome, "
              + "xdg-desktop-portal-kde or xdg-desktop-portal-wlr) and that screen sharing is permitted.";

        throw new ScreenCaptureException(
            $"The desktop portal refused the recording at {member} (response code "
            + $"{response.Code.ToString(CultureInfo.InvariantCulture)}). {advice}");
    }

    /// <summary>What <c>Start</c> answered with: the node to read, its size, and the token to keep.</summary>
    private readonly record struct StartedStream(uint NodeId, int Width, int Height, string? RestoreToken);
}
