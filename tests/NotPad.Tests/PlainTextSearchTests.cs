using NotPad.Core.LargeFiles;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Find/replace for the in-memory note find bar.</summary>
public sealed class PlainTextSearchTests
{
    private static readonly FindOptions _anyCase = new(MatchCase: false, WholeWord: false, UseRegex: false);
    private static readonly FindOptions _exactCase = new(MatchCase: true, WholeWord: false, UseRegex: false);
    private static readonly FindOptions _wholeWord = new(MatchCase: false, WholeWord: true, UseRegex: false);
    private static readonly FindOptions _regex = new(MatchCase: false, WholeWord: false, UseRegex: true);

    private static InMemoryDocument Doc(params string[] lines) => new(string.Join('\n', lines));

    [Fact]
    public void FindNext_FindsAtOrAfterCaret()
    {
        var doc = Doc("foo bar", "bar foo", "foo");
        var match = PlainTextSearch.FindNext(doc, "foo", 0, 1, _anyCase);
        Assert.Equal(new PlainTextSearch.Match(1, 4, 3), match);
    }

    [Fact]
    public void FindNext_WrapsToStart()
    {
        var doc = Doc("apple", "banana");
        var match = PlainTextSearch.FindNext(doc, "apple", 1, 0, _anyCase);
        Assert.Equal(new PlainTextSearch.Match(0, 0, 5), match);   // wrapped
    }

    [Fact]
    public void FindPrevious_FindsBeforeCaretAndWraps()
    {
        var doc = Doc("x y x", "x");
        Assert.Equal(new PlainTextSearch.Match(0, 0, 1), PlainTextSearch.FindPrevious(doc, "x", 0, 4, _anyCase));
        Assert.Equal(new PlainTextSearch.Match(1, 0, 1), PlainTextSearch.FindPrevious(doc, "x", 0, 0, _anyCase)); // wraps to last
    }

    [Fact]
    public void FindNext_CaseSensitivity()
    {
        var doc = Doc("Foo foo FOO");
        Assert.Equal(new PlainTextSearch.Match(0, 4, 3), PlainTextSearch.FindNext(doc, "foo", 0, 0, _exactCase));
        Assert.Equal(new PlainTextSearch.Match(0, 0, 3), PlainTextSearch.FindNext(doc, "foo", 0, 0, _anyCase));
    }

    [Fact]
    public void Find_NoMatchReturnsNull()
    {
        var doc = Doc("hello");
        Assert.Null(PlainTextSearch.FindNext(doc, "zzz", 0, 0, _anyCase));
        Assert.Null(PlainTextSearch.FindNext(doc, string.Empty, 0, 0, _anyCase));
    }

    [Fact]
    public void Count_CountsNonOverlapping()
    {
        var doc = Doc("aaaa", "aa");
        Assert.Equal(3, PlainTextSearch.Count(doc, "aa", _anyCase));   // 2 + 1
    }

    [Fact]
    public void ReplaceAll_ReplacesCountsAndIsOneUndoStep()
    {
        var doc = Doc("cat cat", "dog", "cat");
        var count = PlainTextSearch.ReplaceAll(doc, "cat", "fish", _anyCase);
        Assert.Equal(3, count);
        Assert.Equal("fish fish\ndog\nfish", doc.GetFullText());

        doc.Undo();
        Assert.Equal("cat cat\ndog\ncat", doc.GetFullText());
    }

    [Fact]
    public void ReplaceAll_CaseSensitive()
    {
        var doc = Doc("Cat cat");
        Assert.Equal(1, PlainTextSearch.ReplaceAll(doc, "cat", "dog", _exactCase));
        Assert.Equal("Cat dog", doc.GetFullText());
    }

    [Fact]
    public void FindNextInRange_StaysWithinRange()
    {
        var doc = Doc("x", "x", "x", "x");        // matches on lines 0..3
        // Search only lines 1..2, starting at the top.
        var m = PlainTextSearch.FindNextInRange(doc, "x", 0, 0, startLine: 1, endLine: 2, _anyCase);
        Assert.Equal(new PlainTextSearch.Match(1, 0, 1), m);
        // From line 2 it wraps back to line 1 (not to line 0 or 3).
        var wrapped = PlainTextSearch.FindNextInRange(doc, "x", 2, 1, startLine: 1, endLine: 2, _anyCase);
        Assert.Equal(new PlainTextSearch.Match(1, 0, 1), wrapped);
    }

    [Fact]
    public void CountInRange_CountsOnlyTheRange()
    {
        var doc = Doc("hit", "hit", "hit", "hit");
        Assert.Equal(2, PlainTextSearch.CountInRange(doc, "hit", startLine: 1, endLine: 2, _anyCase));
        Assert.Equal(4, PlainTextSearch.Count(doc, "hit", _anyCase));
    }

    [Fact]
    public void ReplaceAllInRange_ReplacesOnlyTheRange()
    {
        var doc = Doc("cat", "cat", "cat", "cat");
        var n = PlainTextSearch.ReplaceAllInRange(doc, "cat", "dog", startLine: 1, endLine: 2, _anyCase);
        Assert.Equal(2, n);
        Assert.Equal("cat\ndog\ndog\ncat", doc.GetFullText());   // lines 0 and 3 untouched

        doc.Undo();
        Assert.Equal("cat\ncat\ncat\ncat", doc.GetFullText());   // single undo step
    }

    [Fact]
    public void Range_ClampsOutOfBounds()
    {
        var doc = Doc("a", "b");
        Assert.Null(PlainTextSearch.FindNextInRange(doc, "a", 0, 0, startLine: 5, endLine: 9, _anyCase));
        Assert.Equal(0, PlainTextSearch.CountInRange(doc, "a", 5, 9, _anyCase));
    }

    [Fact]
    public void ReplaceAll_NoMatchIsNoOp()
    {
        var doc = Doc("nothing");
        Assert.Equal(0, PlainTextSearch.ReplaceAll(doc, "x", "y", _anyCase));
        Assert.Equal("nothing", doc.GetFullText());
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public void FindNext_WholeWord_SkipsPartialMatches()
    {
        var doc = Doc("concat cats", "a cat here");
        Assert.Equal(new PlainTextSearch.Match(1, 2, 3), PlainTextSearch.FindNext(doc, "cat", 0, 0, _wholeWord));
        Assert.Equal(1, PlainTextSearch.Count(doc, "cat", _wholeWord));
    }

    [Fact]
    public void FindPrev_Regex_FindsLastMatchBeforeCaret()
    {
        var doc = Doc("a1 b22 c333", "d4");
        Assert.Equal(new PlainTextSearch.Match(0, 4, 2), PlainTextSearch.FindPrevious(doc, @"\d+", 0, 7, _regex));

        // Nothing before the very start: wraps to the last match in the document.
        Assert.Equal(new PlainTextSearch.Match(1, 1, 1), PlainTextSearch.FindPrevious(doc, @"\d+", 0, 0, _regex));
    }

    [Fact]
    public void Count_Regex_CountsPerLine()
    {
        var doc = Doc("ab ab", "xx", "ab");
        Assert.Equal(3, PlainTextSearch.Count(doc, "a.", _regex));
        Assert.Equal(0, PlainTextSearch.Count(doc, "^$", _regex));   // empty matches never count
    }

    [Fact]
    public void ReplaceAllInRange_RegexWithGroups_IsOneUndoStep()
    {
        var doc = Doc("john@example", "skip me", "jane@test", "mary@last");
        var n = PlainTextSearch.ReplaceAllInRange(doc, @"(\w+)@(\w+)", "$2 at $1", startLine: 0, endLine: 2, _regex);

        Assert.Equal(2, n);
        Assert.Equal("example at john\nskip me\ntest at jane\nmary@last", doc.GetFullText());

        doc.Undo();
        Assert.Equal("john@example\nskip me\njane@test\nmary@last", doc.GetFullText());
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public void ReplaceAllInRange_Timeout_AppliesNothing()
    {
        // Catastrophic backtracking on every line: the first line already runs past the per-match timeout.
        var line = new string('a', 30) + "!";
        var doc = Doc(line, line, line);

        Assert.Throws<System.Text.RegularExpressions.RegexMatchTimeoutException>(
            () => PlainTextSearch.ReplaceAll(doc, "(a+)+$", "x", _regex));

        Assert.Equal($"{line}\n{line}\n{line}", doc.GetFullText());
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public void InvalidPattern_Throws()
    {
        var doc = Doc("text");
        Assert.Throws<ArgumentException>(() => PlainTextSearch.Count(doc, "(abc", _regex));
    }

    [Fact]
    public void FindNext_PlainOverlap_FindsTheOverlappingMatchAtTheCaret()
    {
        var doc = Doc("aaa");
        Assert.Equal(new PlainTextSearch.Match(0, 1, 2), PlainTextSearch.FindNext(doc, "aa", 0, 1, _anyCase));
    }
}
