using NotPad.Core;
using NotPad.Core.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>Pins language detection and the guarantee that every offered language actually works.</summary>
/// <remarks>
/// <para>
/// The failure this catches is a View menu full of languages that do nothing when selected. The
/// catalogue filters out any language with no TextMate scope, because the editor is handed the
/// scope name and not the language id — an entry with no scope produces a menu item that
/// silently changes nothing, which reads as a broken feature rather than a missing grammar.
/// </para>
/// <para>
/// The extension tests are deliberately limited to the four the acceptance criteria name.
/// Asserting on the whole corpus would pin TextMateSharp's contents rather than this code, and
/// would break on every upstream grammar addition.
/// </para>
/// </remarks>
public sealed class LanguageCatalogTests
{
    private static readonly LanguageCatalog _catalog = new();

    [Fact]
    public void Languages_AreNotEmpty()
    {
        Assert.NotEmpty(_catalog.Languages);
    }

    [Fact]
    public void EveryOfferedLanguage_ResolvesToAScopeName()
    {
        foreach (var language in _catalog.Languages)
        {
            Assert.False(
                string.IsNullOrWhiteSpace(_catalog.GetScopeName(language.Id)),
                $"language '{language.Id}' is offered in the menu, so it must resolve to a scope the editor can install");
        }
    }

    [Fact]
    public void Languages_AreOrderedByDisplayName()
    {
        var displayNames = _catalog.Languages.Select(language => language.DisplayName).ToList();
        var sorted = displayNames.OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToList();

        Assert.Equal(sorted, displayNames);
    }

    [Theory]
    [InlineData(".cs")]
    [InlineData(".py")]
    [InlineData(".json")]
    [InlineData(".md")]
    public void ResolveByPath_KnownExtension_FindsARealLanguage(string extension)
    {
        var languageId = _catalog.ResolveByPath(extension);

        Assert.NotEqual(AppConstants.DEFAULT_LANGUAGE_ID, languageId);
        Assert.True(_catalog.IsKnown(languageId));
        Assert.NotNull(_catalog.GetScopeName(languageId));
    }

    [Theory]
    [InlineData("C:\\code\\Program.cs")]
    [InlineData("/home/user/script.py")]
    [InlineData("appsettings.json")]
    public void ResolveByPath_FullPath_UsesTheExtension(string path)
    {
        Assert.Equal(_catalog.ResolveByPath(Path.GetExtension(path)), _catalog.ResolveByPath(path));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("README")]
    [InlineData(".wibble")]
    [InlineData("thing.zzzznotalanguage")]
    public void ResolveByPath_UnknownOrMissingExtension_FallsBackToPlaintext(string? path)
    {
        Assert.Equal(AppConstants.DEFAULT_LANGUAGE_ID, _catalog.ResolveByPath(path));
    }

    [Fact]
    public void GetScopeName_UnknownLanguageId_ReturnsNull()
    {
        Assert.Null(_catalog.GetScopeName("not-a-language"));
    }

    [Fact]
    public void GetDisplayName_UnknownLanguageId_FallsBackToTheIdItself()
    {
        Assert.Equal("not-a-language", _catalog.GetDisplayName("not-a-language"));
    }

    [Fact]
    public void IsKnown_DistinguishesRealLanguagesFromInvented()
    {
        Assert.True(_catalog.IsKnown(_catalog.Languages[0].Id));
        Assert.False(_catalog.IsKnown("not-a-language"));
    }

    [Fact]
    public void EveryLanguage_HasANonBlankDisplayName()
    {
        foreach (var language in _catalog.Languages)
        {
            Assert.False(string.IsNullOrWhiteSpace(language.DisplayName), $"language '{language.Id}' has no menu label");
        }
    }
}
