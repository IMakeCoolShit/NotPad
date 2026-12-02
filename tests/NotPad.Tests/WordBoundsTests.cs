using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Word detection under the caret — drives double-click word selection.</summary>
public sealed class WordBoundsTests
{
    [Theory]
    [InlineData("hello world", 11, 6, 11)]   // caret at end of "world" -> whole word
    [InlineData("hello world", 8, 6, 11)]    // caret inside "world"
    [InlineData("hello world", 6, 6, 11)]    // caret at start of "world"
    [InlineData("hello world", 0, 0, 5)]     // caret at start of "hello"
    [InlineData("hello world", 3, 0, 5)]     // caret inside "hello"
    public void WordBoundsAt_FindsWord(string line, int column, int start, int end)
    {
        var (s, e) = HugeEditor.WordBoundsAt(line, column);
        Assert.Equal(start, s);
        Assert.Equal(end, e);
    }

    [Theory]
    [InlineData("a  b", 2)]           // caret between two spaces -> no word
    [InlineData("   ", 1)]            // whitespace only
    [InlineData("", 0)]               // empty line
    public void WordBoundsAt_NoWord_ReturnsEmpty(string line, int column)
    {
        var (s, e) = HugeEditor.WordBoundsAt(line, column);
        Assert.Equal(s, e);   // empty range
    }

    [Fact]
    public void WordBoundsAt_CaretAfterWord_WrapsThatWord()
    {
        var (s, e) = HugeEditor.WordBoundsAt("hello world", 5);   // just after "hello"
        Assert.Equal(0, s);
        Assert.Equal(5, e);
    }
}
