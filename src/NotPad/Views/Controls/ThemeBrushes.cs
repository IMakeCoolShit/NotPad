using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace NotPad.Views.Controls;

/// <summary>Theme-aware brush lookup for the hand-drawn controls, which paint without bindings.</summary>
internal static class ThemeBrushes
{
    /// <summary>The brush <paramref name="key"/> names in the control's current theme, or <paramref name="fallback"/>.</summary>
    /// <remarks>The plain <c>TryFindResource(key)</c> is not theme-aware and always returns the Dark entry.</remarks>
    public static IBrush ResolveBrush(this StyledElement element, string key, Color fallback) =>
        element.TryFindResource(key, element.ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : new SolidColorBrush(fallback);
}
