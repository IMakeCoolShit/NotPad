namespace NotPad.Core.Hotkeys;

/// <summary>The backend for a session that cannot have system-wide chords. Does nothing, and says why.</summary>
/// <remarks>
/// <para>
/// This is what a Wayland-only session, a platform with no backend and a failed backend
/// construction all get, and it is what makes "the in-window shortcuts still work" true rather
/// than aspirational: the two <c>KeyBinding</c> entries in <c>MainWindow.axaml</c> are untouched,
/// so refusing the registration is the whole of the degradation.
/// </para>
/// <para>
/// It copies <c>UnsupportedScreenCapture</c> deliberately, down to the empty <c>Dispose</c> — a
/// caller disposes whatever backend it was handed rather than testing which one it got.
/// </para>
/// </remarks>
internal sealed class UnsupportedGlobalHotkeys(string reason) : IGlobalHotkeyBackend
{
    public bool IsSupported => false;

    public string? UnsupportedReason => reason;

    /// <summary>Never raised. Declared because the interface has it.</summary>
    /// <remarks>
    /// The accessors are written out rather than left as a field-like event because an event that
    /// is never raised is <c>CS0067</c>, and a warning is a build error here.
    /// </remarks>
    public event EventHandler<GlobalHotkey>? Pressed
    {
        add
        {
        }

        remove
        {
        }
    }

    public GlobalHotkeyRegistration Register(nint windowHandle, IReadOnlyCollection<GlobalHotkey> hotkeys) => new(false, reason);

    public bool TryHandleNativeMessage(uint message, nint wParam) => false;

    public void Dispose()
    {
        // Nothing was ever registered and no thread was ever started. Declared because the
        // interface is IDisposable and callers dispose unconditionally rather than testing which
        // backend they got.
    }
}
