namespace NotPad.Core.Capture;

/// <summary>The backend for a session that cannot be captured. Everything else still works.</summary>
/// <remarks>
/// <para>
/// This is what a Wayland-only session, a headless machine or an unsupported OS gets, and it is
/// what makes "screenshots are unavailable but the editor is fine" true rather than aspirational.
/// The Screenshot and Record commands are disabled with <see cref="UnsupportedReason"/> as their
/// tooltip; Import and Paste stay enabled; nothing anywhere else changes.
/// </para>
/// <para>
/// <see cref="Capture"/> throws rather than returning a black frame, because a black recording
/// that silently succeeded would be discovered by the user only after they had finished
/// recording the bug they were trying to report.
/// </para>
/// </remarks>
internal sealed class UnsupportedScreenCapture(string reason) : IScreenCapture
{
    public bool IsSupported => false;

    public string? UnsupportedReason => reason;

    public bool IsLikelyXWayland => false;

    public IReadOnlyList<CaptureDisplay> GetDisplays() => [];

    public CaptureRegion GetVirtualScreenBounds() => CaptureRegion.Empty;

    public CapturedFrame Capture(CaptureRegion region) => throw new ScreenCaptureUnsupportedException(reason);

    public void Dispose()
    {
        // Nothing was ever opened. Declared because the interface is IDisposable and callers
        // dispose unconditionally rather than testing which backend they got.
    }
}
