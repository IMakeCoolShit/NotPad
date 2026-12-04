namespace NotPad.Core.Hotkeys;

/// <summary>A platform's way of hearing a chord that another application has focus for.</summary>
/// <remarks>
/// <see cref="Pressed"/> may be raised on any thread (the X11 backend uses its own event thread), so the
/// caller marshals. Refusals (a chord owned elsewhere, Wayland, an unsupported OS) are values, never
/// exceptions, so startup need not guard a convenience feature.
/// </remarks>
internal interface IGlobalHotkeyBackend : IDisposable
{
    /// <summary>False when this session cannot have system-wide chords at all.</summary>
    public bool IsSupported { get; }

    /// <summary>A sentence to show when <see cref="IsSupported"/> is false. Null when it is true.</summary>
    public string? UnsupportedReason { get; }

    /// <summary>Raised once per press. May arrive on any thread; marshal before touching the UI.</summary>
    public event EventHandler<GlobalHotkey>? Pressed;

    /// <summary>Takes the given chords and no others. Called once, on the UI thread, after the window handle exists.</summary>
    /// <param name="windowHandle">
    /// The shell window's native handle. Used by the Windows backend as the <c>RegisterHotKey</c>
    /// target; ignored by the X11 backend, whose grab is on the root window, and by the
    /// unsupported backend.
    /// </param>
    /// <param name="hotkeys">
    /// The chords that have a command behind them. A chord left out is not taken from the rest of
    /// the desktop, so a session without screen capture does not hold Ctrl+Shift+1 for nothing.
    /// </param>
    public GlobalHotkeyRegistration Register(nint windowHandle, IReadOnlyCollection<GlobalHotkey> hotkeys);

    /// <summary>Decodes one native window message. True when it was a hotkey this backend owns.</summary>
    /// <remarks>
    /// Only the Windows backend uses this, because <c>WM_HOTKEY</c> arrives only through the window procedure;
    /// the others return false, which keeps a platform downcast out of <c>GlobalHotkeyService</c>.
    /// </remarks>
    public bool TryHandleNativeMessage(uint message, nint wParam);
}
