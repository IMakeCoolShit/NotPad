using System.Globalization;
using Avalonia.Data.Converters;

namespace NotPad.Converters;

/// <summary>True when the bound value equals the converter parameter. Drives radio-style menus.</summary>
/// <remarks>
/// <para>
/// The Capture menu's Delay, Quality and Display submenus are sets of mutually exclusive toggles
/// bound to one property each. Without this, each would need its own <c>IsChecked</c> property on
/// the ViewModel — nine properties that all have to be kept in step by hand, which is nine
/// chances to leave two ticks showing at once.
/// </para>
/// <para>
/// The comparison is on the string form rather than on the boxed values, because a XAML
/// <c>ConverterParameter</c> arrives as a string and the bound value arrives as an enum. Parsing
/// the parameter into the enum type would work for enums and then quietly fail for the display
/// id, which is a string.
/// </para>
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
