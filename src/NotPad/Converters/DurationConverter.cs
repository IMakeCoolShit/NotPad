using System.Globalization;
using Avalonia.Data.Converters;

namespace NotPad.Converters;

/// <summary>Formats milliseconds as <c>m:ss</c>, widening to <c>h:mm:ss</c> past an hour.</summary>
/// <remarks>
/// <para>
/// The narrow form is used because every duration in this application is a triage recording, and
/// those are measured in seconds. Always printing <c>0:00:07</c> would waste the width the REC
/// indicator has in the status bar for a leading zero that is never interesting.
/// </para>
/// </remarks>
internal sealed class DurationConverter : IValueConverter
{
    /// <summary>A shared instance, so a binding does not allocate a converter per row.</summary>
    internal static readonly DurationConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var milliseconds = value switch
        {
            long asLong => asLong,
            int asInt => asInt,
            _ => -1L
        };

        return milliseconds < 0 ? string.Empty : Format(milliseconds);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Durations are display-only and are never edited.");

    /// <summary>A time to the tenth of a second, as <c>m:ss.t</c>.</summary>
    /// <remarks>Whole seconds are too coarse to edit by: a 1.2 s result would read as "0:01".</remarks>
    internal static string FormatTenths(long milliseconds)
    {
        var clamped = Math.Max(0, milliseconds);
        return string.Create(CultureInfo.InvariantCulture, $"{Format(clamped)}.{clamped % 1000 / 100}");
    }

    internal static string Format(long milliseconds)
    {
        var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));

        return elapsed.TotalHours >= 1
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{elapsed.Minutes}:{elapsed.Seconds:00}");
    }
}
