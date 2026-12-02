namespace NotPad.Core.Hotkeys;

/// <summary>Chooses a hotkey backend for the current platform and session.</summary>
/// <remarks>
/// <b><see cref="Create"/> never throws</b>, for the same reason <c>IScreenCaptureFactory.Create</c>
/// does not: everything it can fail at — a missing <c>libX11</c>, a Wayland session, an operating
/// system with no backend — is ordinary on a portable desktop application, and the correct answer
/// is an <see cref="UnsupportedGlobalHotkeys"/> carrying a sentence the user can read. Throwing
/// would mean the application refuses to start over a convenience feature, and would force a
/// try/catch around a startup path whose only possible handling is the message the returned object
/// already carries.
/// </remarks>
internal interface IGlobalHotkeyBackendFactory
{
    /// <summary>Returns a backend. Never null, never throws. Check <c>IsSupported</c> on it.</summary>
    public IGlobalHotkeyBackend Create();
}
