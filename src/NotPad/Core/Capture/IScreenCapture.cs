namespace NotPad.Core.Capture;

/// <summary>A live connection to the platform's screen-grabbing API.</summary>
/// <remarks>
/// Thread-affine: create, use and dispose on one thread, because an X11 <c>Display*</c> and a GDI device
/// context are not thread safe. Instances are per-operation. Native handles open lazily, so the first property
/// read decides <see cref="IsSupported"/>.
/// </remarks>
internal interface IScreenCapture : IDisposable
{
    /// <summary>False when this session cannot be captured. Check before every other member.</summary>
    public bool IsSupported { get; }

    /// <summary>A sentence to show the user when <see cref="IsSupported"/> is false. Null when it is true.</summary>
    public string? UnsupportedReason { get; }

    /// <summary>
    /// True on a Wayland session reached through XWayland. Capture works, but native Wayland
    /// windows may come out black, which is worth warning about once rather than letting the
    /// user conclude the app is broken.
    /// </summary>
    public bool IsLikelyXWayland { get; }

    /// <summary>The monitors, or an empty list when capture is unsupported.</summary>
    public IReadOnlyList<CaptureDisplay> GetDisplays();

    /// <summary>The bounding box of every monitor. The default capture region.</summary>
    public CaptureRegion GetVirtualScreenBounds();

    /// <summary>Captures <paramref name="region"/> into a pooled BGRA32 top-down frame.</summary>
    /// <remarks>The caller owns the returned frame and must dispose it on every path.</remarks>
    /// <exception cref="ScreenCaptureUnsupportedException"><see cref="IsSupported"/> is false.</exception>
    /// <exception cref="ScreenCaptureException">The native call failed.</exception>
    public CapturedFrame Capture(CaptureRegion region);
}
