namespace NotPad.Core.Capture.Linux;

/// <summary>
/// Every bus name, object path, interface, member and option key the XDG desktop portals are
/// addressed by. Nothing else in the application spells one of these out.
/// </summary>
/// <remarks>
/// <para>
/// D-Bus has no compiler. A misspelled member name is not a build error, it is a
/// <c>org.freedesktop.DBus.Error.UnknownMethod</c> at the moment the user presses the screenshot
/// key, on a desktop the developer does not have. Collecting the strings here means each one is
/// written exactly once and can be checked against the portal specification in one place.
/// </para>
/// <para>
/// The names follow the specification at
/// <c>https://flatpak.github.io/xdg-desktop-portal/docs/</c>. Where a value is an enumeration in
/// the specification it is a named constant here rather than a bare number, because
/// <c>cursor_mode = 2</c> tells a reader nothing and
/// <see cref="CURSOR_MODE_EMBEDDED"/> tells them everything.
/// </para>
/// </remarks>
internal static class PortalNames
{
    /// <summary>The well-known name every desktop portal front end owns.</summary>
    internal const string DESKTOP_BUS_NAME = "org.freedesktop.portal.Desktop";

    internal const string DESKTOP_OBJECT_PATH = "/org/freedesktop/portal/desktop";

    internal const string REQUEST_INTERFACE = "org.freedesktop.portal.Request";
    internal const string REQUEST_RESPONSE_SIGNAL = "Response";

    internal const string SESSION_INTERFACE = "org.freedesktop.portal.Session";
    internal const string SESSION_CLOSE_METHOD = "Close";

    internal const string SCREENSHOT_INTERFACE = "org.freedesktop.portal.Screenshot";
    internal const string SCREENSHOT_METHOD = "Screenshot";

    internal const string SCREEN_CAST_INTERFACE = "org.freedesktop.portal.ScreenCast";
    internal const string CREATE_SESSION_METHOD = "CreateSession";
    internal const string SELECT_SOURCES_METHOD = "SelectSources";
    internal const string START_METHOD = "Start";
    internal const string OPEN_PIPE_WIRE_REMOTE_METHOD = "OpenPipeWireRemote";

    internal const string GLOBAL_SHORTCUTS_INTERFACE = "org.freedesktop.portal.GlobalShortcuts";
    internal const string BIND_SHORTCUTS_METHOD = "BindShortcuts";
    internal const string LIST_SHORTCUTS_METHOD = "ListShortcuts";
    internal const string ACTIVATED_SIGNAL = "Activated";

    internal const string OPEN_URI_INTERFACE = "org.freedesktop.portal.OpenURI";
    internal const string OPEN_FILE_METHOD = "OpenFile";

    internal const string PROPERTIES_INTERFACE = "org.freedesktop.DBus.Properties";
    internal const string PROPERTIES_GET_METHOD = "Get";
    internal const string VERSION_PROPERTY = "version";
    internal const string AVAILABLE_CURSOR_MODES_PROPERTY = "AvailableCursorModes";
    internal const string AVAILABLE_SOURCE_TYPES_PROPERTY = "AvailableSourceTypes";

    internal const string BUS_DAEMON_NAME = "org.freedesktop.DBus";
    internal const string BUS_DAEMON_OBJECT_PATH = "/org/freedesktop/DBus";
    internal const string BUS_DAEMON_INTERFACE = "org.freedesktop.DBus";
    internal const string NAME_HAS_OWNER_METHOD = "NameHasOwner";
    internal const string GET_NAME_OWNER_METHOD = "GetNameOwner";
    internal const string START_SERVICE_BY_NAME_METHOD = "StartServiceByName";

    /// <summary>Every portal call takes one of these so the caller can predict the request path.</summary>
    internal const string HANDLE_TOKEN_OPTION = "handle_token";

    internal const string SESSION_HANDLE_TOKEN_OPTION = "session_handle_token";
    internal const string INTERACTIVE_OPTION = "interactive";
    internal const string TYPES_OPTION = "types";
    internal const string MULTIPLE_OPTION = "multiple";
    internal const string CURSOR_MODE_OPTION = "cursor_mode";
    internal const string PERSIST_MODE_OPTION = "persist_mode";
    internal const string RESTORE_TOKEN_OPTION = "restore_token";
    internal const string SHORTCUTS_OPTION = "shortcuts";
    internal const string DESCRIPTION_OPTION = "description";
    internal const string PREFERRED_TRIGGER_OPTION = "preferred_trigger";
    internal const string WRITABLE_OPTION = "writable";
    internal const string ASK_OPTION = "ask";

    internal const string URI_RESULT = "uri";
    internal const string SESSION_HANDLE_RESULT = "session_handle";
    internal const string STREAMS_RESULT = "streams";
    internal const string RESTORE_TOKEN_RESULT = "restore_token";
    internal const string SIZE_STREAM_PROPERTY = "size";
    internal const string POSITION_STREAM_PROPERTY = "position";

    /// <summary>The request completed and <c>results</c> is populated.</summary>
    internal const uint RESPONSE_SUCCESS = 0;

    /// <summary>The user pressed Cancel, or refused the permission dialog.</summary>
    internal const uint RESPONSE_CANCELLED = 1;

    /// <summary>The request ended some other way — the portal backend died, or refused outright.</summary>
    internal const uint RESPONSE_ENDED = 2;

    /// <summary>ScreenCast source type: a whole monitor. The only one this application asks for.</summary>
    internal const uint SOURCE_TYPE_MONITOR = 1;

    internal const uint CURSOR_MODE_HIDDEN = 1;

    /// <summary>The pointer is drawn into the frames. What a bug report almost always wants.</summary>
    internal const uint CURSOR_MODE_EMBEDDED = 2;

    /// <summary>The session may be restored later with a token, without asking the user again.</summary>
    internal const uint PERSIST_MODE_PERSISTENT = 2;

    /// <summary>
    /// The first ScreenCast version that understands <see cref="PERSIST_MODE_OPTION"/>. Older
    /// portals ignore unknown options rather than failing, but asking for a token that can never
    /// be issued would make every recording prompt and the log would not say why.
    /// </summary>
    internal const uint SCREEN_CAST_PERSIST_MODE_VERSION = 4;

    /// <summary>The prefix the portal builds every <c>Request</c> object path from.</summary>
    internal const string REQUEST_PATH_PREFIX = "/org/freedesktop/portal/desktop/request/";

    /// <summary>The prefix the portal builds every <c>Session</c> object path from.</summary>
    internal const string SESSION_PATH_PREFIX = "/org/freedesktop/portal/desktop/session/";

    /// <summary>Set on every session that talks to a portal. Its absence is the "no portal" test.</summary>
    internal const string SESSION_BUS_ADDRESS_ENVIRONMENT_VARIABLE = "DBUS_SESSION_BUS_ADDRESS";
}
