using System.Globalization;
using Avalonia.Data.Converters;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.Views.Controls;

/// <summary>
/// A track's kind, row count, whether it is empty and whether the tracks are compact, to its height on the timeline, so
/// its header is as tall as its rows.
/// </summary>
internal sealed class TrackHeightConverter : IMultiValueConverter
{
    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Count >= 2 && values[0] is SequenceTrackKind kind && values[1] is int rows
            ? TimelineMetrics.TrackHeight(kind, rows, values.Count >= 3 && values[2] is true, values.Count >= 4 && values[3] is true)
            : TimelineMetrics.LOOK_ROW_HEIGHT;
}
