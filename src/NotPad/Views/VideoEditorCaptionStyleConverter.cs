using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media.Imaging;
using NotPad.Core.Recording.Editing;

namespace NotPad.Views;

/// <summary>
/// A caption style to the little picture on its chip in the Text tab: sample words drawn in that style by the same
/// painter the preview and the saved video use, so the chip shows exactly what the style looks like.
/// </summary>
internal sealed class VideoEditorCaptionStyleConverter : IValueConverter
{
    private const int SAMPLE_WIDTH = 192;
    private const int SAMPLE_HEIGHT = 108;

    /// <summary>One picture per style, made once: the chips are drawn on the UI thread, which is where these are built.</summary>
    private static readonly Dictionary<CaptionCard, Bitmap> _samples = [];

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not CaptionCard card)
        {
            return null;
        }

        if (!_samples.TryGetValue(card, out var sample))
        {
            using MemoryStream png = new(PictureLooksPainter.RenderStyleSamplePng(SampleOf(card), SAMPLE_WIDTH, SAMPLE_HEIGHT));
            sample = new Bitmap(png);
            _samples[card] = sample;
        }

        return sample;
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Caption styles are shown, never edited.");

    /// <summary>Words that show what the style is for.</summary>
    internal static Caption SampleOf(CaptionCard card)
    {
        var (text, second, placement, size) = card switch
        {
            CaptionCard.Headline => ("Headline", "A smaller line", CaptionPlacement.Bottom, CaptionSize.Large),
            CaptionCard.LowerThird => ("Alex Morgan", "Founder", CaptionPlacement.Bottom, CaptionSize.Large),
            CaptionCard.Subtitle => ("Like film subtitles", string.Empty, CaptionPlacement.Bottom, CaptionSize.Large),
            CaptionCard.Statement => ("Big idea", string.Empty, CaptionPlacement.Middle, CaptionSize.Medium),
            CaptionCard.Label => ("New", string.Empty, CaptionPlacement.Top, CaptionSize.Large),
            _ => ("Words", string.Empty, CaptionPlacement.Middle, CaptionSize.Large)
        };
        return new Caption(Guid.Empty, text, placement, size, new TimeRange(0, 1), default, card, second, card == CaptionCard.Label ? CaptionColor.Yellow : CaptionColor.White);
    }
}
