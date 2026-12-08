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

/// <summary>
/// The choices for saving an MP4 edit: quality, picture size, and whether the sound is left out. The defaults are what
/// saving did before there were choices. A .nxrec is copied frame for frame and ignores them all.
/// </summary>
internal sealed record VideoSaveOptions(SaveQuality Quality = SaveQuality.Balanced, SaveSize Size = SaveSize.Original, bool WithoutSound = false)
{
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
