namespace NotPad.Core.Capture;

/// <summary>A rectangle in virtual-screen coordinates, which may be negative on multi-monitor setups.</summary>
/// <remarks>
/// <see cref="X"/> and <see cref="Y"/> may be negative (a monitor left of the primary). Clamping them would
/// capture the wrong screen, so the only clamping is in <see cref="Intersect"/>, which yields an empty region.
/// </remarks>
internal readonly record struct CaptureRegion(int X, int Y, int Width, int Height)
{
    public static readonly CaptureRegion Empty = new(0, 0, 0, 0);

    public bool IsEmpty => Width <= 0 || Height <= 0;

    /// <summary>Pixel count as a <c>long</c>, because an 8K virtual desktop overflows an <c>int</c>.</summary>
    public long PixelCount => (long)Width * Height;

    public int Right => X + Width;

    public int Bottom => Y + Height;

    /// <summary>The overlap of two regions, or <see cref="Empty"/> when they do not overlap.</summary>
    public CaptureRegion Intersect(CaptureRegion other)
    {
        var left = Math.Max(X, other.X);
        var top = Math.Max(Y, other.Y);
        var right = Math.Min(Right, other.Right);
        var bottom = Math.Min(Bottom, other.Bottom);

        return right <= left || bottom <= top
            ? Empty
            : new CaptureRegion(left, top, right - left, bottom - top);
    }
}
