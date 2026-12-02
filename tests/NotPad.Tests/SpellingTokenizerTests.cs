using NotPad.Core.Spelling;
using Xunit;

namespace NotPad.Tests;

/// <summary>Which words on a line spell check looks at, and which it leaves alone.</summary>
public sealed class SpellingTokenizerTests
{
    private const int NO_LIMIT = 10_000;

    private static List<string> Words(string line, int maxChars = NO_LIMIT) =>
        [.. SpellingTokenizer.Scan(line, maxChars).Select(w => line.Substring(w.Start, w.Length))];

    [Theory]
    [InlineData("see https://example.com/path now", "see|now")]
    [InlineData("mail me at bob@example.org today", "mail|me|at|today")]
    [InlineData(@"open C:\Users\docs\readme please", "open|please")]
    [InlineData("the file notes.txt is here", "the|file|is|here")]
    [InlineData("abc123 and x2 and v10", "and|and")]
    [InlineData("NASA and the FBI said", "and|the|said")]
    [InlineData("call getValue or NotPad", "call|or")]
    [InlineData("snake_case word", "word")]
    [InlineData("a I x ok", "ok")]
    public void Scan_SkipsUrlsEmailsPathsDigitsAllCapsAndCamelCase(string line, string expected)
    {
        Assert.Equal(expected.Split('|'), Words(line));
    }

    [Fact]
    public void Scan_KeepsApostropheWords()
    {
        Assert.Equal(["don't", "it’s", "dogs"], Words("don't it’s dogs' "));
    }

    [Fact]
    public void Scan_StopsAtMaxChars()
    {
        const string line = "hello world again";
        Assert.Equal(["hello"], Words(line, 8));      // "world" is cut by the limit, so it is not returned
        Assert.Equal(["hello", "world"], Words(line, 11));
        Assert.Empty(Words(line, 0));
    }

    [Fact]
    public void Scan_SentenceEndAndCapitalisedWords_AreChecked()
    {
        Assert.Equal(["Hello", "there", "Done"], Words("Hello there. Done!"));
    }
}
