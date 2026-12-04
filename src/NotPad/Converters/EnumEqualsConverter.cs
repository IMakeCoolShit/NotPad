using System.Globalization;
using Avalonia.Data.Converters;

namespace NotPad.Converters;

/// <summary>True when the bound value equals the converter parameter. Drives radio-style menus.</summary>
/// <remarks>
/// Lets the Capture menu's exclusive submenus bind to one property each instead of a bool per item.
/// Compares string forms, because <c>ConverterParameter</c> arrives as a string and the bound value may be an
/// enum or (for the display id) a string.
/// </remarks>
internal sealed class EnumEqualsConverter : IValueConverter
{
    /// <summary>A shared instance, so a binding does not allocate a converter per menu item.</summary>
    internal static readonly EnumEqualsConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value == null)
        {
            return parameter == null;
        }

        return parameter != null
            && string.Equals(value.ToString(), parameter.ToString(), StringComparison.Ordinal);
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Menu ticks are set by commands, never by two-way binding.");
}
