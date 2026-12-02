namespace NotPad.Core.Models;

/// <summary>The global spell-check switch, stored as JSON under <c>app_meta</c>.</summary>
/// <remarks>Each note also has its own switch; spelling is checked only where both are on.</remarks>
internal sealed record SpellingPreferences(bool Enabled)
{
    public static SpellingPreferences Default { get; } = new(true);
}