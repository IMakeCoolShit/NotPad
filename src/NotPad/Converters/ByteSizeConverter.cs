using System.Globalization;
using Avalonia.Data.Converters;

namespace NotPad.Converters;

/// <summary>Formats a byte count as <c>1.4 MB</c>.</summary>
/// <remarks>
/// <para>
/// Uses powers of 1024 with the short SI-style suffixes, which is what Windows Explorer and every
/// Linux file manager show. Being pedantically correct with KiB/MiB here would make the number
/// disagree with the one the user sees when they go and look at the file.
/// </para>
/// </remarks>
internal sealed class ByteSizeConverter : IValueConverter
{
    private const long SCALE = 1024;

    /// <summary>A shared instance, so a binding does not allocate a converter per tile.</summary>
    internal static readonly ByteSizeConverter Instance = new();

    private static readonly string[] _units = ["B", "KB", "MB", "GB", "TB"];

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var bytes = value switch
        {
            long asLong => asLong,
            int asInt => asInt,
            _ => -1L
        };

        return bytes < 0 ? string.Empty : Format(bytes);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Byte sizes are display-only and are never edited.");

    /// <summary>Whole numbers below a kilobyte, one decimal above it. Also used by status text.</summary>
    internal static string Format(long bytes)
    {
        double scaled = bytes;
        var unit = 0;

        while (scaled >= SCALE && unit < _units.Length - 1)
        {
            scaled /= SCALE;
            unit++;
        }

        return unit == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes} {_units[0]}")
            : string.Create(CultureInfo.InvariantCulture, $"{scaled:0.#} {_units[unit]}");
    }
}
