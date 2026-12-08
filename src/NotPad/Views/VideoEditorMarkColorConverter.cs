using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using NotPad.Core.Recording.Editing;

namespace NotPad.Views;

/// <summary>A mark's or caption's colour to the brush its swatch is filled with: the same colour it is drawn and saved in.</summary>
internal sealed class VideoEditorMarkColorConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var shade = value switch
        {
            MarkColor mark => PictureLooksPainter.ColorOf(mark),
            CaptionColor words => PictureLooksPainter.ColorOf(words),
            _ => (SkiaSharp.SKColor?)null
        };
        if (shade == null)
        {
            return null;
        }

        return new ImmutableSolidColorBrush(Color.FromRgb(shade.Value.Red, shade.Value.Green, shade.Value.Blue));
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Mark colours are shown, never edited.");
}
