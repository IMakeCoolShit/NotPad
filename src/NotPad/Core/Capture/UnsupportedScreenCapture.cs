namespace NotPad.Core.Capture;

/// <summary>The backend for a session that cannot be captured. Everything else still works.</summary>
/// <remarks>
/// Screenshot and Record are disabled with <see cref="UnsupportedReason"/> as the tooltip; everything else
/// works. <see cref="Capture"/> throws rather than returning a black frame, which would only be noticed after
/// the recording.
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
