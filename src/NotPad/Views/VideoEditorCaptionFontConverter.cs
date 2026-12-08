using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using NotPad.Core.Recording.Editing;

namespace NotPad.Views;

/// <summary>A lettering to the font its chip is written in: the family the words are drawn and saved in on this computer.</summary>
internal sealed class VideoEditorCaptionFontConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is CaptionFont font ? new FontFamily(PictureLooksPainter.TypefaceOf(font).FamilyName) : null;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Letterings are shown, never edited.");
}
