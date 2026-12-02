using System.Globalization;
using Tmds.DBus.Protocol;

namespace NotPad.Core.Capture.Linux;

/// <summary>Writes the leading arguments of a portal call, before the trailing options dictionary.</summary>
/// <remarks>
/// A delegate rather than <c>Action&lt;MessageWriter&gt;</c> because <c>MessageWriter</c> is a
/// <c>ref struct</c> and therefore cannot be a generic type argument. Passing it by reference is
/// also what the writer's own API expects.
/// </remarks>
internal delegate void PortalArgumentWriter(ref MessageWriter writer);

/// <summary>
/// A session-bus connection to <c>org.freedesktop.portal.Desktop</c>, and the request/response
/// dance every portal call is built out of.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every portal method answers twice.</b> The method call returns the object path of a
/// <c>Request</c>, and the real answer arrives later as a <c>Response</c> signal on that path.
/// Between the two the portal may put a permission dialog in front of the user, which is why the
/// timeout here is minutes rather than seconds: the user is reading a dialog, not hanging.
/// </para>
/// <para>
/// <b>The subscription is in place before the call is sent, and that is the whole reason
/// <c>handle_token</c> exists.</b> The portal derives the request path from the caller's unique
/// bus name and the token, so the path can be computed before the method is invoked. Subscribing
/// afterwards — using the path the method returned — loses every request the portal answers
/// immediately, which is exactly what a screenshot on a desktop that has already been granted
/// permission does.
/// </para>
/// <para>
/// <b>Only the D-Bus plumbing lives here.</b> Which portal, which options and what to do with the
/// results belong to the callers, so that this class has one reason to change: the shape of the
/// Request pattern, which has not changed since the portal specification was written.
/// </para>
/// <para>
/// <b>Deliberately not marked as Linux-only.</b> Every call it makes is to the D-Bus protocol
/// library or to the framework; nothing here is a P/Invoke. Annotating it would put
/// <c>CA1416</c> — a build error in this repository — on the tests that check its request-path
/// arithmetic, which is the part most worth testing and the part that has no platform in it.
/// </para>
/// </remarks>
internal sealed class XdgPortalClient : IDisposable
{
    /// <summary>
    /// How long a portal call may take. Long because a permission dialog is a human waiting.
    /// </summary>
    /// <remarks>
    /// It exists at all so that a portal backend which dies mid-request cannot hang the capture
    /// thread for the rest of the session. A recording that never starts and never fails is worse
    /// than one that fails with a sentence.
    /// </remarks>
    private static readonly TimeSpan _requestTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Prefix for the generated handle tokens, so they are identifiable on the bus.</summary>
    private const string HANDLE_TOKEN_PREFIX = "notpad_";

    private readonly DBusConnection _connection;
    private readonly ILogSink _log;
    private readonly string _senderKey;
    private readonly string _portalUniqueName;

    private int _tokenCounter;
    private bool _disposed;

    private XdgPortalClient(DBusConnection connection, string senderKey, string portalUniqueName, ILogSink log)
    {
        _connection = connection;
        _senderKey = senderKey;
        _portalUniqueName = portalUniqueName;
        _log = log;
    }

    /// <summary>
    /// Connects to the session bus and confirms the desktop portal is answering, or explains why
    /// it is not. Never throws.
    /// </summary>
    /// <remarks>
    /// A missing portal is an ordinary situation — a minimal window manager, a container, a
    /// machine where only <c>grim</c> is installed — and the caller's response to it is to try the
    /// next thing, not to unwind. The reason is written for the user, so it names the packages.
    /// </remarks>
    internal static XdgPortalClient? TryConnect(ILogSink log, out string? reason)
    {
        var address = DBusAddress.Session;

        if (string.IsNullOrEmpty(address))
        {
            reason =
                "There is no D-Bus session bus in this session ($DBUS_SESSION_BUS_ADDRESS is not set), "
                + "so the desktop portal that Wayland screen capture goes through cannot be reached.";
            return null;
        }

        DBusConnection? connection = null;

        try
        {
            connection = new DBusConnection(address);
            connection.ConnectAsync().AsTask().GetAwaiter().GetResult();

            if (!HasPortalOnBus(connection))
            {
                connection.Dispose();
                reason =
                    "The XDG desktop portal is not running, so this Wayland session cannot be captured. "
                    + "Install xdg-desktop-portal together with the backend for your desktop "
                    + "(xdg-desktop-portal-gnome, xdg-desktop-portal-kde or xdg-desktop-portal-wlr).";
                return null;
            }

            var portalUniqueName = GetPortalUniqueName(connection);

            if (string.IsNullOrEmpty(portalUniqueName))
            {
                connection.Dispose();
                reason = "The desktop portal claims the bus name but has no owner, so it cannot be called.";
                return null;
            }

            var uniqueName = connection.UniqueName;

            if (string.IsNullOrEmpty(uniqueName))
            {
                // Every connected client has one. An empty name means the handshake did not really
                // finish, and every request path derived from it would be wrong.
                connection.Dispose();
                reason = "The D-Bus session bus did not give this application a name, so the desktop portal "
                    + "cannot be addressed.";
                return null;
            }

            reason = null;

            return new XdgPortalClient(connection, BuildSenderKey(uniqueName), portalUniqueName, log);
        }
        catch (Exception ex)
        {
            // A probe, not an operation: the caller's next move is to try X11 or a command-line
            // screenshot tool, and every way a bus connection can fail — a dead socket, a refused
            // authentication, a D-Bus library that is not there — has the same answer. This is the
            // same last-resort boundary ScreenCaptureFactory.Create documents, one layer down.
            connection?.Dispose();
            log.Warn($"XdgPortalClient - could not reach the desktop portal - {ex.GetType().Name}: {ex.Message}");

            reason =
                $"The desktop portal could not be reached ({ex.GetType().Name}), so this Wayland session "
                + "cannot be captured through it.";
            return null;
        }
    }

    /// <summary>The unique bus name, with the punctuation the portal strips out of request paths.</summary>
    /// <remarks>
    /// The portal builds <c>/org/freedesktop/portal/desktop/request/1_42/token</c> from the
    /// caller's <c>:1.42</c>. Getting this wrong means subscribing to a path nothing is ever sent
    /// to, and every portal call then times out after two minutes with no explanation.
    /// </remarks>
    internal static string BuildSenderKey(string uniqueName) =>
        uniqueName.StartsWith(':') ? uniqueName[1..].Replace('.', '_') : uniqueName.Replace('.', '_');

    /// <summary>The request object path the portal will use for <paramref name="handleToken"/>.</summary>
    internal static string BuildRequestPath(string senderKey, string handleToken) =>
        $"{PortalNames.REQUEST_PATH_PREFIX}{senderKey}/{handleToken}";

    /// <summary>A token unique within this process, and legal in a D-Bus object path.</summary>
    /// <remarks>
    /// Object path elements may only contain <c>[A-Za-z0-9_]</c>, which rules out a GUID's dashes
    /// and anything derived from a user-supplied string. A counter is enough: the path is also
    /// scoped by this connection's unique bus name, so two processes cannot collide.
    /// </remarks>
    internal string NextHandleToken() =>
        HANDLE_TOKEN_PREFIX + Interlocked.Increment(ref _tokenCounter).ToString(CultureInfo.InvariantCulture);

    /// <summary>Calls a portal method and waits for the <c>Response</c> signal it finishes with.</summary>
    /// <param name="interfaceName">The portal interface, from <see cref="PortalNames"/>.</param>
    /// <param name="member">The method, from <see cref="PortalNames"/>.</param>
    /// <param name="signature">The full D-Bus signature including the trailing <c>a{sv}</c>.</param>
    /// <param name="writeLeadingArguments">Writes everything before the options dictionary.</param>
    /// <param name="options">
    /// The options dictionary. <c>handle_token</c> is added here, overwriting anything the caller
    /// put there, because this method owns the subscription that depends on it.
    /// </param>
    /// <param name="cancellationToken">Cancels the wait, not the request the portal is showing.</param>
    /// <exception cref="ScreenCaptureException">The portal refused, died or never answered.</exception>
    internal async Task<PortalResponse> CallWithRequestAsync(
        string interfaceName,
        string member,
        string signature,
        PortalArgumentWriter writeLeadingArguments,
        Dictionary<string, VariantValue> options,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var handleToken = NextHandleToken();
        options[PortalNames.HANDLE_TOKEN_OPTION] = handleToken;

        var expectedPath = BuildRequestPath(_senderKey, handleToken);

        TaskCompletionSource<PortalResponse> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using var subscription = await WatchResponseAsync(expectedPath, completion);

        var requestPath = await SendRequestAsync(interfaceName, member, signature, writeLeadingArguments, options);

        // Every portal since the token was specified honours it. A backend that does not has
        // already answered on a path nobody is listening to, so the only thing left is to say so
        // rather than time out in two minutes with no explanation.
        if (!string.Equals(requestPath, expectedPath, StringComparison.Ordinal))
        {
            _log.Warn(
                $"XdgPortalClient - the portal ignored handle_token - Expected={expectedPath} Actual={requestPath}");

            using var fallbackSubscription = await WatchResponseAsync(requestPath, completion);
            return await AwaitResponseAsync(completion, interfaceName, member, cancellationToken);
        }

        return await AwaitResponseAsync(completion, interfaceName, member, cancellationToken);
    }

    /// <summary>Calls a portal method that answers directly, with no <c>Request</c> object.</summary>
    /// <remarks>
    /// <c>OpenPipeWireRemote</c> is the only one of these the application uses. It returns the file
    /// descriptor in the method reply itself, because there is nothing for the user to approve —
    /// the approval happened during <c>Start</c>.
    /// </remarks>
    internal Task<TResult> CallDirectAsync<TResult>(
        string interfaceName,
        string member,
        string signature,
        PortalArgumentWriter writeArguments,
        MessageValueReader<TResult> readReply)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return _connection.CallMethodAsync(
            BuildMessage(interfaceName, member, signature, writeArguments),
            readReply);
    }

    /// <summary>Reads a <c>u</c> property off a portal interface, or null when it is not published.</summary>
    /// <remarks>
    /// Used for <c>version</c>, <c>AvailableCursorModes</c> and <c>AvailableSourceTypes</c>. A
    /// missing property is not an error: it means an older portal, and the caller's answer is to
    /// stop asking for the newer feature rather than to fail.
    /// </remarks>
    internal async Task<uint?> TryGetUInt32PropertyAsync(string interfaceName, string propertyName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            return await _connection.CallMethodAsync(
                BuildMessage(
                    PortalNames.PROPERTIES_INTERFACE,
                    PortalNames.PROPERTIES_GET_METHOD,
                    "ss",
                    (ref MessageWriter writer) =>
                    {
                        writer.WriteString(interfaceName);
                        writer.WriteString(propertyName);
                    }),
                static (Message message, object? state) => message.GetBodyReader().ReadVariantValue().GetUInt32());
        }
        catch (Exception ex) when (ex is DBusExceptionBase or InvalidOperationException)
        {
            // An older portal, or one whose property is a different type. Both mean "assume the
            // feature is absent", which is what a null return says.
            _log.Info(
                $"XdgPortalClient - property unavailable - Interface={interfaceName} Property={propertyName} "
                + $"Cause={ex.GetType().Name}");
            return null;
        }
    }

    /// <summary>Closes a portal session object. Failure is logged, never thrown.</summary>
    /// <remarks>
    /// This runs on the teardown path of a recording that may itself already be failing. Throwing
    /// here would replace the explanation the user needs with one about a session that was going
    /// away regardless — the portal drops it when this connection closes.
    /// </remarks>
    internal void CloseSession(string sessionHandle)
    {
        if (_disposed || string.IsNullOrEmpty(sessionHandle))
        {
            return;
        }

        try
        {
            _connection.CallMethodAsync(
                BuildMessage(
                    PortalNames.SESSION_INTERFACE,
                    PortalNames.SESSION_CLOSE_METHOD,
                    string.Empty,
                    (ref MessageWriter writer) => { },
                    sessionHandle)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is DBusExceptionBase or ObjectDisposedException)
        {
            _log.Info($"XdgPortalClient - the screen cast session was already gone - {ex.GetType().Name}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _connection.Dispose();
    }

    private static bool HasPortalOnBus(DBusConnection connection)
    {
        if (CallNameHasOwner(connection))
        {
            return true;
        }

        try
        {
            // The portal is D-Bus activatable on every desktop that ships it, and on a freshly
            // logged-in session nothing may have woken it yet. Asking is cheaper than telling the
            // user to install something they already have.
            using var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(
                destination: PortalNames.BUS_DAEMON_NAME,
                path: PortalNames.BUS_DAEMON_OBJECT_PATH,
                @interface: PortalNames.BUS_DAEMON_INTERFACE,
                member: PortalNames.START_SERVICE_BY_NAME_METHOD,
                signature: "su");
            writer.WriteString(PortalNames.DESKTOP_BUS_NAME);
            writer.WriteUInt32(0u);

            connection.CallMethodAsync(writer.CreateMessage()).GetAwaiter().GetResult();
        }
        catch (DBusExceptionBase)
        {
            // Not activatable either. The NameHasOwner below is still worth one more try, because
            // some session managers start the portal in parallel with the application.
        }

        return CallNameHasOwner(connection);
    }

    private static bool CallNameHasOwner(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalNames.BUS_DAEMON_NAME,
            path: PortalNames.BUS_DAEMON_OBJECT_PATH,
            @interface: PortalNames.BUS_DAEMON_INTERFACE,
            member: PortalNames.NAME_HAS_OWNER_METHOD,
            signature: "s");
        writer.WriteString(PortalNames.DESKTOP_BUS_NAME);

        return connection.CallMethodAsync(
            writer.CreateMessage(),
            static (Message message, object? state) => message.GetBodyReader().ReadBool()).GetAwaiter().GetResult();
    }

    /// <summary>
    /// The portal's unique bus name, which is what its signals are actually sent from.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Resolving this up front rather than matching on the well-known name is load-bearing, not
    /// tidiness.</b> A signal's <c>sender</c> field carries the unique name — <c>:1.6</c>, never
    /// <c>org.freedesktop.portal.Desktop</c> — so a subscription written against the well-known
    /// name has to resolve the owner before it can match anything, and that resolution is another
    /// round trip on the same connection. <c>Screenshot</c> takes a few seconds and the resolution
    /// wins the race; <c>ScreenCast.CreateSession</c> answers in about two milliseconds and it does
    /// not. The symptom was a recording that failed with "the portal did not answer" while the
    /// portal had in fact answered immediately, which is a difficult thing to be told.
    /// </para>
    /// <para>
    /// It is also the tighter filter. Nothing but the portal can then deliver a <c>Response</c>
    /// this application will act on, and a <c>Response</c> carries a URI to read and a session to
    /// record from.
    /// </para>
    /// </remarks>
    private static string? GetPortalUniqueName(DBusConnection connection)
    {
        using var writer = connection.GetMessageWriter();
        writer.WriteMethodCallHeader(
            destination: PortalNames.BUS_DAEMON_NAME,
            path: PortalNames.BUS_DAEMON_OBJECT_PATH,
            @interface: PortalNames.BUS_DAEMON_INTERFACE,
            member: PortalNames.GET_NAME_OWNER_METHOD,
            signature: "s");
        writer.WriteString(PortalNames.DESKTOP_BUS_NAME);

        return connection.CallMethodAsync(
            writer.CreateMessage(),
            static (Message message, object? state) => message.GetBodyReader().ReadString()).GetAwaiter().GetResult();
    }

    private static PortalResponse ReadPortalResponse(Message message, object? state)
    {
        var reader = message.GetBodyReader();
        var code = reader.ReadUInt32();

        return new PortalResponse(code, reader.ReadDictionaryOfStringToVariantValue());
    }

    private ValueTask<IDisposable> WatchResponseAsync(string path, TaskCompletionSource<PortalResponse> completion) =>
        _connection.WatchSignalAsync(
            _portalUniqueName,
            path,
            PortalNames.REQUEST_INTERFACE,
            PortalNames.REQUEST_RESPONSE_SIGNAL,
            ReadPortalResponse,
            notification => OnResponseNotification(notification, completion),
            ObserverFlags.EmitOnConnectionClosed | ObserverFlags.EmitOnReaderFailed,
            emitOnCapturedContext: false);

    /// <summary>Completes the pending call from one signal notification. Never throws.</summary>
    /// <remarks>
    /// <para>
    /// <b>The order of the three tests is the contract, not a style choice.</b>
    /// <c>Notification.Exception</c> throws <see cref="InvalidOperationException"/> unless
    /// <c>IsCompletion</c> is true, so reading it first — the obvious way to write this — throws on
    /// the very notification that carries the answer. The library treats a signal handler that
    /// throws as a broken connection and tears the whole connection down, so the symptom was every
    /// portal call reporting "the portal did not answer" while the portal had answered in
    /// milliseconds.
    /// </para>
    /// <para>
    /// <b>Nothing may escape this method, for the same reason.</b> A throw here costs the D-Bus
    /// connection, not just this request.
    /// </para>
    /// </remarks>
    private void OnResponseNotification(
        Notification<PortalResponse> notification, TaskCompletionSource<PortalResponse> completion)
    {
        try
        {
            if (notification.HasValue)
            {
                completion.TrySetResult(notification.Value);
                return;
            }

            if (!notification.IsCompletion)
            {
                return;
            }

            // The connection went away, or the body could not be read, before the portal answered.
            // Without this the capture thread waits out the full timeout for something that can
            // never arrive.
            completion.TrySetException(
                notification.Exception
                ?? new ScreenCaptureException("The connection to the desktop portal closed before it answered."));
        }
        catch (Exception ex)
        {
            _log.Error("XdgPortalClient - a portal response notification could not be handled", ex);
            completion.TrySetException(
                new ScreenCaptureException($"The desktop portal's answer could not be read: {ex.Message}", ex));
        }
    }

    private Task<string> SendRequestAsync(
        string interfaceName,
        string member,
        string signature,
        PortalArgumentWriter writeLeadingArguments,
        Dictionary<string, VariantValue> options) =>
        _connection.CallMethodAsync(
            BuildMessage(
                interfaceName,
                member,
                signature,
                (ref MessageWriter writer) =>
                {
                    writeLeadingArguments(ref writer);
                    writer.WriteDictionary(options);
                }),
            static (Message message, object? state) => message.GetBodyReader().ReadObjectPathAsString());

    private static async Task<PortalResponse> AwaitResponseAsync(
        TaskCompletionSource<PortalResponse> completion,
        string interfaceName,
        string member,
        CancellationToken cancellationToken)
    {
        try
        {
            return await completion.Task.WaitAsync(_requestTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw new ScreenCaptureException(
                $"The desktop portal did not answer {interfaceName}.{member} within "
                + $"{_requestTimeout.TotalMinutes.ToString(CultureInfo.InvariantCulture)} minutes.");
        }
    }

    private MessageBuffer BuildMessage(
        string interfaceName,
        string member,
        string signature,
        PortalArgumentWriter writeArguments,
        string? objectPath = null)
    {
        // Not a using declaration: the writer has to be passed by reference to writeArguments, and
        // a using variable is readonly. The try/finally does the same job.
        var writer = _connection.GetMessageWriter();

        try
        {
            writer.WriteMethodCallHeader(
                destination: PortalNames.DESKTOP_BUS_NAME,
                path: objectPath ?? PortalNames.DESKTOP_OBJECT_PATH,
                @interface: interfaceName,
                member: member,
                signature: string.IsNullOrEmpty(signature) ? null : signature);

            writeArguments(ref writer);

            return writer.CreateMessage();
        }
        finally
        {
            writer.Dispose();
        }
    }
}
