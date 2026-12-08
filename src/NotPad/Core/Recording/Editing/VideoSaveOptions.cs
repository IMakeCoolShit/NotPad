using System.Globalization;

namespace NotPad.Core.Recording.Editing;

/// <summary>How hard a saved MP4 is squeezed: the trade between file size and sharpness.</summary>
internal enum SaveQuality
{
    /// <summary>A smaller file, a little softer: for sharing.</summary>
    Smaller,

    /// <summary>Looks like the original: what saving always did.</summary>
    Balanced,

    /// <summary>The sharpest picture and the biggest file.</summary>
    Best,
}

/// <summary>How tall a saved MP4's picture is: as recorded, or brought down to a common size.</summary>
internal enum SaveSize
{
    Original,
    Hd1080,
    Hd720,
}

/// <summary>What the saved video is made for: its shape, or a moving picture (GIF) without sound.</summary>
internal enum SaveShape
{
    /// <summary>The picture's own shape, as recorded (or cropped).</summary>
    Original,

    /// <summary>Wide, 16:9, 1920 × 1080: YouTube and computer screens.</summary>
    Wide,

    /// <summary>Tall, 9:16, 1080 × 1920: phones (Shorts, Reels, TikTok).</summary>
    Tall,

    /// <summary>Square, 1:1, 1080 × 1080: posts.</summary>
    Square,

    /// <summary>A GIF: a short moving picture without sound, for chats and pages.</summary>
    Gif,
}

/// <summary>
/// The choices for saving an MP4 edit: quality, picture size, and whether the sound is left out. The defaults are what
/// saving did before there were choices. A .nxrec is copied frame for frame and ignores them all.
/// </summary>
/// <param name="FillFrame">
/// For a shape narrower than the picture: fill it with a window that follows what matters (marks, close-ups) rather than
/// fitting the whole picture inside it over a blurred copy.
/// </param>
internal sealed record VideoSaveOptions(
    SaveQuality Quality = SaveQuality.Balanced,
    SaveSize Size = SaveSize.Original,
    bool WithoutSound = false,
    SaveShape Shape = SaveShape.Original,
    bool FillFrame = false)
{
    /// <summary>A GIF's frame rate and widest edge: smooth enough, and small enough to send.</summary>
    internal const int GIF_FPS = 15;

    internal const int GIF_MAX_EDGE = 640;

    /// <summary>The long and short edges of a shaped video: 1080p, or 720p when the smaller size is picked.</summary>
    private const int LONG_EDGE_1080 = 1920;
    private const int SHORT_EDGE_1080 = 1080;
    private const int LONG_EDGE_720 = 1280;
    private const int SHORT_EDGE_720 = 720;

    /// <summary>True when the result is a GIF rather than an MP4.</summary>
    public bool IsGif => Shape == SaveShape.Gif;

    /// <summary>The fixed picture a shape fills, or null for the picture's own shape (and a GIF, which keeps it too).</summary>
    public (int Width, int Height)? Canvas
    {
        get
        {
            var (longEdge, shortEdge) = Size == SaveSize.Hd720 ? (LONG_EDGE_720, SHORT_EDGE_720) : (LONG_EDGE_1080, SHORT_EDGE_1080);
            return Shape switch
            {
                SaveShape.Wide => (longEdge, shortEdge),
                SaveShape.Tall => (shortEdge, longEdge),
                SaveShape.Square => (shortEdge, shortEdge),
                _ => null
            };
        }
    }

    internal const string SMALLER_CRF = "28";
    internal const string BALANCED_CRF = "20";
    internal const string BEST_CRF = "17";
    internal const string BEST_PRESET = "medium";

    private const int HEIGHT_1080 = 1080;
    private const int HEIGHT_720 = 720;

    public static VideoSaveOptions Default { get; } = new();

    /// <summary>True when nothing differs from <see cref="Default"/>.</summary>
    public bool IsDefault => this == Default;

    /// <summary>The height a size brings the picture down to, or null for the original.</summary>
    public static int? HeightOf(SaveSize size) => size switch
    {
        SaveSize.Hd1080 => HEIGHT_1080,
        SaveSize.Hd720 => HEIGHT_720,
        _ => null
    };

    /// <summary>
    /// The height the saved picture is scaled to, or null when it stays as it is: the original size, or a size no
    /// smaller than the source (a picture is never made bigger).
    /// </summary>
    public int? TargetHeight(int? sourceHeight) =>
        HeightOf(Size) is { } height && sourceHeight is { } source && source > height ? height : null;

    /// <summary>The sizes worth offering for a picture <paramref name="sourceHeight"/> tall: the original, and every smaller one.</summary>
    public static IReadOnlyList<SaveSize> SizesFor(int sourceHeight) =>
        [SaveSize.Original, .. new[] { SaveSize.Hd1080, SaveSize.Hd720 }.Where(size => sourceHeight > HeightOf(size))];

    /// <summary>The software encoder's quality number for this choice: lower is sharper and bigger.</summary>
    public string Crf => Quality switch
    {
        SaveQuality.Smaller => SMALLER_CRF,
        SaveQuality.Best => BEST_CRF,
        _ => BALANCED_CRF
    };

    /// <summary>The width a picture <paramref name="width"/> by <paramref name="height"/> gets at <paramref name="targetHeight"/>, kept even.</summary>
    public static int ScaledWidth(int width, int height, int targetHeight) =>
        height <= 0 ? 0 : (int)Math.Round((double)width * targetHeight / height / 2, MidpointRounding.AwayFromZero) * 2;

    /// <summary>"1280 × 720": a size in words for the options.</summary>
    public static string Dimensions(int width, int height) =>
        string.Create(CultureInfo.CurrentCulture, $"{width} × {height}");
}
