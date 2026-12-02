using NotPad.Views.Controls;
using TextMateSharp.Grammars;
using Xunit;

namespace NotPad.Tests;

/// <summary>The windowed syntax highlighter used by the huge-file editor produces coloured token runs.</summary>
public sealed class HugeSyntaxTests
{
    [Fact]
    public void Highlights_CSharpTokens_ProducesColouredRuns()
    {
        var registry = new RegistryOptions(ThemeName.DarkPlus);
        var scope = registry.GetScopeByLanguageId("csharp");
        var highlighter = SyntaxHighlighter.TryCreate(registry, scope);
        Assert.NotNull(highlighter);

        string[] lines = ["public class Foo", "{", "    int x = 42; // note", "}"];
        highlighter!.EnsureRange(0, lines.Length - 1, i => lines[i]);

        // The declaration line has keywords, so it must produce coloured runs.
        Assert.NotEmpty(highlighter.Runs(0));

        // The comment line has a comment and a number, also coloured.
        Assert.NotEmpty(highlighter.Runs(2));
    }

    [Fact]
    public void UnknownScope_ReturnsNull()
    {
        var registry = new RegistryOptions(ThemeName.DarkPlus);
        Assert.Null(SyntaxHighlighter.TryCreate(registry, "source.nonexistent-language"));
        Assert.Null(SyntaxHighlighter.TryCreate(registry, null));
    }

    [Fact]
    public void InvalidateFrom_DropsCachedRuns()
    {
        var registry = new RegistryOptions(ThemeName.DarkPlus);
        var highlighter = SyntaxHighlighter.TryCreate(registry, registry.GetScopeByLanguageId("csharp"));
        Assert.NotNull(highlighter);

        string[] lines = ["var a = 1;", "var b = 2;", "var c = 3;"];
        highlighter!.EnsureRange(0, 2, i => lines[i]);
        Assert.NotEmpty(highlighter.Runs(2));

        highlighter.InvalidateFrom(1);
        Assert.Empty(highlighter.Runs(2));   // dropped
        Assert.NotEmpty(highlighter.Runs(0)); // kept
    }
}
