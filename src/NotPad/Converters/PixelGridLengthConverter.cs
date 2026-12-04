using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace NotPad.Converters;

/// <summary>Two-way bridge between a <c>double</c> of pixels and a <c>GridLength</c>.</summary>
/// <remarks>
/// A <c>GridSplitter</c> writes a <c>GridLength</c> into <c>ColumnDefinition.Width</c>, never into the child's
/// <c>Width</c>, so the panel width must be bound through the column for a drag to persist.
/// <see cref="ConvertBack"/> answers zero for star or auto lengths rather than throwing.
/// </remarks>
internal sealed class PixelGridLengthConverter : IValueConverter
{
    /// <summary>A shared instance, so a binding does not allocate a converter per control.</summary>
    internal static readonly PixelGridLengthConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double pixels || !double.IsFinite(pixels) || pixels < 0)
        {
            return new GridLength(0, GridUnitType.Pixel);
        }

        return new GridLength(pixels, GridUnitType.Pixel);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is GridLength { IsAbsolute: true } length)
        {
            return length.Value;
        }

        return 0d;
    }
}
