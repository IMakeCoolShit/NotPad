using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using NotPad.Core.Recording.Editing;

namespace NotPad.Views;

/// <summary>A mark's colour to the brush its swatch is filled with: the same colour the mark is drawn and saved in.</summary>
internal sealed class VideoEditorMarkColorConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not MarkColor color)
        {
            return null;
        }

        var shade = PictureLooksPainter.ColorOf(color);
        return new ImmutableSolidColorBrush(Color.FromRgb(shade.Red, shade.Green, shade.Blue));
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Mark colours are shown, never edited.");
}
