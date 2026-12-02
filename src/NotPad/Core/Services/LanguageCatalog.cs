using System.Collections.Frozen;
using TextMateSharp.Grammars;

namespace NotPad.Core.Services;

/// <summary>One selectable language in the View menu.</summary>
internal sealed record LanguageInfo(string Id, string DisplayName, string ScopeName);

/// <summary>The syntax-highlighting language list, resolved once and cached.</summary>
/// <remarks>
/// <para>
/// Wraps <c>TextMateSharp</c>'s <c>RegistryOptions</c>, which reads its grammar and theme corpus
/// from embedded resources on first construction. That is not free, and the View menu, every
/// file open and every tab switch all ask the same questions of it, so the answers are computed
/// once here and served from frozen lookups afterwards.
/// </para>
/// <para>
/// <b>This file is allowed in <c>Core</c>.</b> <c>RegistryOptions</c> comes from TextMateSharp,
/// a plain tokenisation library with no UI dependency. The Avalonia-specific part — installing
/// the grammar into the editor control — lives in the view's code-behind, which is where an
/// imperative call that cannot be expressed in XAML belongs.
/// </para>
/// </remarks>
internal sealed class LanguageCatalog
{
    private readonly RegistryOptions _registry;
    private readonly FrozenDictionary<string, LanguageInfo> _byId;
    private readonly FrozenDictionary<string, string> _languageIdByExtension;

    public LanguageCatalog()
    {
        // The theme argument only decides which colour set the registry hands out; the language
        // and grammar corpus is the same regardless. Dark is the app's only theme.
        _registry = new RegistryOptions(ThemeName.DarkPlus);

        Dictionary<string, LanguageInfo> byId = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> byExtension = new(StringComparer.OrdinalIgnoreCase);

        foreach (var language in _registry.GetAvailableLanguages())
        {
            if (string.IsNullOrWhiteSpace(language.Id) || byId.ContainsKey(language.Id))
            {
                continue;
            }

            var scopeName = _registry.GetScopeByLanguageId(language.Id);
            if (string.IsNullOrWhiteSpace(scopeName))
            {
                // A language with no scope cannot be handed to the editor, so offering it in the
                // menu would produce an item that silently does nothing when selected.
                continue;
            }

            byId[language.Id] = new LanguageInfo(language.Id, BuildDisplayName(language), scopeName);

            if (language.Extensions == null)
            {
                continue;
            }

            foreach (var extension in language.Extensions)
            {
                if (!string.IsNullOrWhiteSpace(extension))
                {
                    // First language to claim an extension keeps it. The corpus has overlaps and
                    // an arbitrary but stable winner beats a choice that changes between runs.
                    byExtension.TryAdd(extension, language.Id);
                }
            }
        }

        _byId = byId.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        _languageIdByExtension = byExtension.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

        Languages = byId.Values
            .OrderBy(language => language.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Every selectable language, ordered by display name. Never empty.</summary>
    public IReadOnlyList<LanguageInfo> Languages { get; }

    /// <summary>True when the id names a language this build can actually highlight.</summary>
    public bool IsKnown(string languageId) => _byId.ContainsKey(languageId);

    /// <summary>
    /// The language for a file path or bare extension, or <c>plaintext</c> when nothing matches.
    /// </summary>
    /// <remarks>
    /// Falling back rather than refusing is deliberate: an unknown extension means "open it as
    /// text", which is what a notepad does. Refusing would make the app unable to open a file it
    /// is perfectly capable of editing.
    /// </remarks>
    public string ResolveByPath(string? pathOrExtension)
    {
        if (string.IsNullOrWhiteSpace(pathOrExtension))
        {
            return AppConstants.DEFAULT_LANGUAGE_ID;
        }

        var extension = pathOrExtension.StartsWith('.')
            ? pathOrExtension
            : Path.GetExtension(pathOrExtension);

        if (string.IsNullOrWhiteSpace(extension))
        {
            return AppConstants.DEFAULT_LANGUAGE_ID;
        }

        return _languageIdByExtension.TryGetValue(extension, out var languageId)
            ? languageId
            : AppConstants.DEFAULT_LANGUAGE_ID;
    }

    /// <summary>The TextMate scope name to hand to the editor, or null for an unknown id.</summary>
    public string? GetScopeName(string languageId) =>
        _byId.TryGetValue(languageId, out var language) ? language.ScopeName : null;

    /// <summary>The menu label for a language id. Falls back to the id itself.</summary>
    public string GetDisplayName(string languageId) =>
        _byId.TryGetValue(languageId, out var language) ? language.DisplayName : languageId;

    /// <summary>The registry the editor control needs in order to install a grammar and a theme.</summary>
    /// <remarks>
    /// Exposed rather than wrapped because <c>InstallTextMate</c> takes the registry itself, and
    /// building a facade over a type that is only ever passed straight through would be ceremony
    /// with no seam behind it.
    /// </remarks>
    public RegistryOptions Registry => _registry;

    /// <summary>Prefers the first alias, which is the human-readable name; falls back to the id.</summary>
    private static string BuildDisplayName(Language language)
    {
        if (language.Aliases != null)
        {
            foreach (var alias in language.Aliases)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                {
                    return alias;
                }
            }
        }

        return language.Id;
    }
}
