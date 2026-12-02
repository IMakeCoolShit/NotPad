using System.Diagnostics;
using System.Text.RegularExpressions;
using NotPad.Core.LargeFiles;
using Xunit;

namespace NotPad.Tests;

/// <summary>The find bar's query: plain, whole word and regex matching within a line, and replacement expansion.</summary>
public sealed class FindPatternTests
{
    private const int TIMEOUT_ASSERT_MS = 2_000;

    private static readonly FindOptions _plain = new(MatchCase: false, WholeWord: false, UseRegex: false);
    private static readonly FindOptions _wholeWord = new(MatchCase: false, WholeWord: true, UseRegex: false);
    private static readonly FindOptions _regex = new(MatchCase: false, WholeWord: false, UseRegex: true);
    private static readonly FindOptions _regexMatchCase = new(MatchCase: true, WholeWord: false, UseRegex: true);

    private static FindPattern Create(string query, FindOptions options)
    {
        Assert.True(FindPattern.TryCreate(query, options, out var pattern, out var error), error);
        return pattern;
    }

    [Fact]
    public void TryCreate_EmptyQuery_ReturnsFalseWithoutError()
    {
        Assert.False(FindPattern.TryCreate(string.Empty, _regex, out var pattern, out var error));
        Assert.Null(pattern);
        Assert.Null(error);
    }

    [Fact]
    public void TryCreate_InvalidRegex_ReturnsFalseWithMessage()
    {
        Assert.False(FindPattern.TryCreate("(abc", _regex, out var pattern, out var error));
        Assert.Null(pattern);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryCreate_NewlineInPattern_IsRejected()
    {
        Assert.False(FindPattern.TryCreate(@"a\nb", _regex, out _, out var regexError));
        Assert.Equal(FindPattern.MULTILINE_ERROR, regexError);

        Assert.False(FindPattern.TryCreate("a\nb", _plain, out _, out var plainError));
        Assert.Equal(FindPattern.MULTILINE_ERROR, plainError);

        // An escaped backslash followed by n is a literal backslash and 'n', not a line break.
        Assert.True(FindPattern.TryCreate(@"a\\nb", _regex, out _, out _));
    }

    [Fact]
    public void WholeWord_Plain_DoesNotMatchInsideWord()
    {
        var hits = Create("cat", _wholeWord).Matches("concat cat cats").ToList();
        Assert.Equal([new SearchHitInLine(7, 3)], hits);
    }

    [Fact]
    public void WholeWord_Unicode_TreatsAccentedLettersAsWordChars()
    {
        var pattern = Create("caf", _wholeWord);
        Assert.Empty(pattern.Matches("un café noir"));                         // "é" is a letter, so "caf" is inside a word
        Assert.Equal([new SearchHitInLine(3, 4)], Create("café", _wholeWord).Matches("un café noir").ToList());
    }

    [Fact]
    public void Regex_IgnoreCaseUnlessMatchCase()
    {
        Assert.Single(Create("hello", _regex).Matches("HeLLo world"));
        Assert.Empty(Create("hello", _regexMatchCase).Matches("HeLLo world"));
    }

    [Fact]
    public void Regex_ZeroLengthMatches_AreSkipped()
    {
        Assert.Empty(Create("^", _regex).Matches("abc"));
        Assert.Equal([new SearchHitInLine(1, 2), new SearchHitInLine(5, 1)], Create("a*", _regex).Matches("baab a").ToList());
    }

    [Fact]
    public void Expand_DollarOneInsertsGroup()
    {
        var pattern = Create(@"(\w+)@(\w+)", _regex);
        const string line = "mail john@example now";
        Assert.Equal("example at john", pattern.Expand(line, 5, 12, "$2 at $1"));
        Assert.Null(pattern.Expand(line, 0, 4, "$2 at $1"));   // not a match: the caller skips it
    }

    [Fact]
    public void Expand_PlainMode_DollarIsLiteral()
    {
        Assert.Equal("$1 cost", Create("price", _plain).Expand("the price", 4, 5, "$1 cost"));
        Assert.Equal("$1", Create("price", _wholeWord).Expand("the price", 4, 5, "$1"));
    }

    [Fact]
    public void CatastrophicPattern_TimesOutNotHangs()
    {
        var pattern = Create("(a+)+$", _regex);
        var line = new string('a', 30) + "!";
        var clock = Stopwatch.StartNew();

        Assert.Throws<RegexMatchTimeoutException>(() => pattern.Matches(line).ToList());
        Assert.True(clock.ElapsedMilliseconds < TIMEOUT_ASSERT_MS, $"took {clock.ElapsedMilliseconds} ms");
    }

    [Fact]
    public void Matches_FromStartColumn_SeesTheCharBeforeForWholeWord()
    {
        // Starting mid-word must not make the tail of a word look like a whole word.
        Assert.Empty(Create("cat", _wholeWord).Matches("concat", 3));
    }
}
