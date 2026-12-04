namespace NotPad.Core.Hotkeys;

/// <summary>The backend for a session that cannot have system-wide chords. Does nothing, and says why.</summary>
/// <remarks>
/// Used for Wayland-only sessions, unsupported platforms and failed backend construction; the in-window key
/// bindings keep working. <c>Dispose</c> is empty so callers can dispose whatever backend they were given.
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
