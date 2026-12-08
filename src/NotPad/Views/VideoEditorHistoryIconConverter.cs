using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>
/// A history entry's kind to its icon. The shapes are the editor window's own icon resources, handed in where the
/// converter is declared, so every icon is drawn in one place.
/// </summary>
internal sealed class VideoEditorHistoryIconConverter : IValueConverter
{
    public Geometry? Opened { get; set; }

    public Geometry? Cut { get; set; }

    public Geometry? DeletedPart { get; set; }

    public Geometry? KeptOnly { get; set; }

    public Geometry? Trimmed { get; set; }

    public Geometry? Split { get; set; }

    public Geometry? Joined { get; set; }

    public Geometry? Restored { get; set; }

    public Geometry? StartedOver { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            EditorHistoryKind.Opened => Opened,
            EditorHistoryKind.Cut => Cut,
            EditorHistoryKind.DeletedPart => DeletedPart,
            EditorHistoryKind.KeptOnly => KeptOnly,
            EditorHistoryKind.Trimmed => Trimmed,
            EditorHistoryKind.Split => Split,
            EditorHistoryKind.Joined => Joined,
            EditorHistoryKind.Restored => Restored,
            EditorHistoryKind.StartedOver => StartedOver,
            _ => null
        };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("History icons are shown, never edited.");
}
