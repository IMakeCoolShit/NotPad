using System.Globalization;
using Avalonia.Controls;
using Avalonia.Data.Converters;

namespace NotPad.Converters;

/// <summary>Two-way bridge between a <c>double</c> of pixels and a <c>GridLength</c>.</summary>
/// <remarks>
/// <para>
/// <b>This exists so the side panel is genuinely resizable.</b> A <c>GridSplitter</c> writes a
/// <c>GridLength</c> into the adjacent <c>ColumnDefinition.Width</c>; it does not and cannot write
/// the child control's <c>Width</c> property. The panel used to carry a two-way binding on its own
/// <c>Width</c> inside an <c>Auto</c> column, so the drag moved the column, the child stayed at the
/// value it was born with, and the binding never fired back — which is why the persisted width was
/// always the field initialiser and the restore was a no-op.
/// </para>
/// <para>
/// <see cref="ConvertBack"/> answers zero for a star or auto length rather than throwing. Neither
/// is a pixel count, and a binding failure at that point would leave the ViewModel holding a stale
/// width with nothing to say about it.
/// </para>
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
