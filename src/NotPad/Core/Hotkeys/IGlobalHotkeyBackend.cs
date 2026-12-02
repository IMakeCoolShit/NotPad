namespace NotPad.Core.Hotkeys;

/// <summary>A platform's way of hearing a chord that another application has focus for.</summary>
/// <remarks>
/// <para>
/// <b><see cref="Pressed"/> may be raised on any thread.</b> The Windows backend raises it from the
/// window procedure, which is the UI thread; the X11 backend raises it from its own event thread.
/// The caller marshals, exactly as <c>RecordingSession.Failed</c> requires.
/// </para>
/// <para>
/// <b>Nothing here throws for a refusal.</b> A chord another application owns, a Wayland session
/// and an unsupported operating system are all values, not exceptions — a startup path that has to
/// guard a convenience feature with a try/catch is the shape this avoids.
/// </para>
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
    /// Only the Windows backend needs this: <c>WM_HOTKEY</c> arrives through the window procedure
    /// and there is no other way in. The alternative — a downcast to the Windows backend inside
    /// <c>GlobalHotkeyService</c> — would put a platform test in the one layer that is supposed not
    /// to have one, so the neutral method that the other two backends answer <c>false</c> to is the
    /// cheaper honesty.
    /// </remarks>
    public bool TryHandleNativeMessage(uint message, nint wParam);
}
