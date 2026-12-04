namespace NotPad.Core.Hotkeys;

/// <summary>Chooses a hotkey backend for the current platform and session.</summary>
/// <remarks>
/// <see cref="Create"/> never throws: every failure is ordinary on a desktop and becomes an
/// <see cref="UnsupportedGlobalHotkeys"/> carrying a readable reason.
/// </remarks>
internal interface IGlobalHotkeyBackendFactory
{
    /// <summary>Returns a backend. Never null, never throws. Check <c>IsSupported</c> on it.</summary>
    public IGlobalHotkeyBackend Create();
}
