namespace NotPad.Core.Capture;

/// <summary>A live connection to the platform's screen-grabbing API.</summary>
/// <remarks>
/// <para>
/// <b>Thread-affine: create it, use it and dispose it on one thread.</b> An X11 <c>Display*</c>
/// is not thread safe and a GDI device context belongs to the thread that created it. Rather
/// than bolt a lock onto that and hope, instances are short-lived and per-operation: a
/// screenshot creates one on a worker task, takes a frame and disposes it; a recording creates
/// one on its own capture thread and disposes it there.
/// </para>
/// <para>
/// Native handles are opened lazily on first use, so the very first property read is what
/// establishes the connection — and therefore what determines <see cref="IsSupported"/>.
/// </para>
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
