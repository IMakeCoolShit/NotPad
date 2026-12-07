using System.Globalization;

namespace NotPad.Core.Recording.Editing.Playback;

/// <summary>
/// The size playback frames are decoded at: the video scaled down to fit a preview box, never up, with even sides.
/// Smaller frames mean less to decode, pipe and copy thirty times a second; the preview is shown smaller anyway.
/// </summary>
internal readonly record struct PreviewSize(int Width, int Height)
{
    internal const int MAX_WIDTH = 960;
    internal const int MAX_HEIGHT = 540;

    /// <summary>Used when the video's own size could not be read; the picture is letterboxed into it.</summary>
    internal static PreviewSize Fallback { get; } = new(640, 360);

    private const int MIN_SIDE = 2;

    public int FrameBytes => Width * Height * 4;

    /// <summary>The preview size for a <paramref name="width"/> by <paramref name="height"/> video.</summary>
    public static PreviewSize Fit(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return Fallback;
        }

        var scale = Math.Min(1d, Math.Min((double)MAX_WIDTH / width, (double)MAX_HEIGHT / height));
        return new PreviewSize(Even(width * scale), Even(height * scale));
    }

    /// <summary>
    /// ffmpeg's filter to this size: scaled to fit and padded, so a video whose size was misread still fills the
    /// frame exactly rather than tearing the raw stream.
    /// </summary>
    public string ScaleFilter() => string.Create(
        CultureInfo.InvariantCulture,
        $"scale={Width}:{Height}:force_original_aspect_ratio=decrease:flags=bilinear,pad={Width}:{Height}:(ow-iw)/2:(oh-ih)/2");

    private static int Even(double side) => Math.Max(MIN_SIDE, (int)Math.Round(side) & ~1);
}
