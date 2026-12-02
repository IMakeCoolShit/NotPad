using NotPad.Core;
using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>The history window's line diff.</summary>
/// <remarks>Guards correctness of the edit script (line numbers included) and the size bounds that keep a diff from exhausting memory.</remarks>
public sealed class LineDiffTests
{
    [Fact]
    public void Compute_IdenticalTexts_AreAllSame()
    {
        var result = LineDiff.Compute("a\nb\nc", "a\nb\nc");

        Assert.False(result.TooLarge);
        Assert.All(result.Lines, line => Assert.Equal(DiffKind.Same, line.Kind));
        Assert.Equal(3, result.Lines.Count);
    }

    [Fact]
    public void Compute_InsertDeleteReplace_ProducesTheMinimalScriptWithLineNumbers()
    {
        var result = LineDiff.Compute("a\nb\nc\nd", "a\nx\nc\nd\ne");

        Assert.Equal(
            [
                new DiffLine(DiffKind.Same, 1, 1, "a"),
                new DiffLine(DiffKind.Removed, 2, null, "b"),
                new DiffLine(DiffKind.Added, null, 2, "x"),
                new DiffLine(DiffKind.Same, 3, 3, "c"),
                new DiffLine(DiffKind.Same, 4, 4, "d"),
                new DiffLine(DiffKind.Added, null, 5, "e")
            ],
            result.Lines);
    }

    [Fact]
    public void Compute_ScatteredEdits_ReconstructBothSides()
    {
        var oldLines = Enumerable.Range(0, 300).Select(i => $"line {i}").ToList();
        var newLines = oldLines.Where((_, i) => i % 7 != 0).Select((line, i) => i % 11 == 0 ? line + " edited" : line).ToList();

        var result = LineDiff.Compute(string.Join('\n', oldLines), string.Join('\n', newLines));

        Assert.Equal(oldLines, result.Lines.Where(l => l.Kind != DiffKind.Added).Select(l => l.Text));
        Assert.Equal(newLines, result.Lines.Where(l => l.Kind != DiffKind.Removed).Select(l => l.Text));
    }

    [Fact]
    public void Compute_EmptyAgainstText_IsAllAdded()
    {
        var result = LineDiff.Compute(string.Empty, "one\ntwo");

        Assert.Equal([DiffKind.Added, DiffKind.Added], result.Lines.Select(l => l.Kind));
    }

    [Fact]
    public void Compute_BeyondTheLineCap_IsTooLarge()
    {
        var huge = string.Join('\n', Enumerable.Repeat("x", AppConstants.MAX_DIFF_LINES + 1));

        Assert.True(LineDiff.Compute(huge, "x").TooLarge);
    }

    [Fact]
    public void Compute_BeyondTheEditDistanceCap_IsTooLarge()
    {
        var count = (LineDiff.MAX_EDIT_DISTANCE / 2) + 1;
        var oldText = string.Join('\n', Enumerable.Range(0, count).Select(i => $"old {i}"));
        var newText = string.Join('\n', Enumerable.Range(0, count).Select(i => $"new {i}"));

        Assert.True(LineDiff.Compute(oldText, newText).TooLarge);
    }

    [Fact]
    public void Compute_LineLists_MatchesTheStringOverload()
    {
        var fromText = LineDiff.Compute("a\nb\nc\nd", "a\nx\nc\nd\ne");

        var fromLines = LineDiff.Compute(["a", "b", "c", "d"], ["a", "x", "c", "d", "e"]);

        Assert.False(fromLines.TooLarge);
        Assert.Equal(fromText.Lines, fromLines.Lines);
    }

    [Fact]
    public void Compute_LineLists_OverTheLineCap_IsTooLarge()
    {
        var huge = Enumerable.Repeat("x", AppConstants.MAX_DIFF_LINES + 1).ToList();

        Assert.True(LineDiff.Compute(huge, ["x"]).TooLarge);
        Assert.True(LineDiff.Compute(["x"], huge).TooLarge);
    }
}
