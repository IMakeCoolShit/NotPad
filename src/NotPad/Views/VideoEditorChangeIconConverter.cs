using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>
/// A Changes entry's kind to its icon. The shapes are the editor window's own icon resources, handed in where the
/// converter is declared, so every icon is drawn in one place.
/// </summary>
internal sealed class VideoEditorChangeIconConverter : IValueConverter
{
    public Geometry? TrimmedStart { get; set; }

    public Geometry? TrimmedEnd { get; set; }

    public Geometry? Cut { get; set; }

    public Geometry? Muted { get; set; }

    public Geometry? Split { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            EditorChangeKind.TrimmedStart => TrimmedStart,
            EditorChangeKind.TrimmedEnd => TrimmedEnd,
            EditorChangeKind.Cut => Cut,
            EditorChangeKind.Muted => Muted,
            EditorChangeKind.Split => Split,
            _ => null
        };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Change icons are shown, never edited.");
}
