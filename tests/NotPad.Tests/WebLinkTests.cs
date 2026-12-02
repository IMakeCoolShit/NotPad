using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Finding web addresses in plain note text.</summary>
/// <remarks>
/// Pins the two ways this goes wrong: sentence punctuation after an address being opened as part
/// of it, and anything other than http(s) ever being offered to the browser.
/// </remarks>
public sealed class WebLinkTests
{
    [Theory]
    [InlineData("see https://example.com/a?b=1.", "https://example.com/a?b=1")]
    [InlineData("(docs at https://en.wikipedia.org/wiki/Foo_(bar))", "https://en.wikipedia.org/wiki/Foo_(bar)")]
    [InlineData("(https://example.com)", "https://example.com")]
    [InlineData("go to www.example.org, then", "www.example.org")]
    [InlineData("HTTP://EXAMPLE.COM!", "HTTP://EXAMPLE.COM")]
    public void Scan_TrimsSentencePunctuation(string text, string expected)
    {
        var (start, length, url) = Assert.Single(WebLink.Scan(text));

        Assert.Equal(expected, url);
        Assert.Equal(expected, text.Substring(start, length));
    }

    [Theory]
    [InlineData("no links here")]
    [InlineData("ftp://example.com")]
    [InlineData("[Screenshot1]")]
    [InlineData("www.")]
    [InlineData("https://.a")]
    [InlineData("www.bank.com@evil.test")]
    [InlineData("https://user:pw@example.com")]
    public void Scan_IgnoresNonLinksAndSpoofedHosts(string text) => Assert.Empty(WebLink.Scan(text));

    [Fact]
    public void Scan_StartsAfterCjkTextAndStopsAtFullWidthPunctuation()
    {
        var (_, _, url) = Assert.Single(WebLink.Scan("请访问https://example.com，谢谢"));

        Assert.Equal("https://example.com", url);
    }

    [Fact]
    public void Scan_ManyUnbalancedClosingParens_IsLinearAndTrimsThem()
    {
        var text = "https://a.b/" + new string(')', 1500);

        var (_, _, url) = Assert.Single(WebLink.Scan(text));

        Assert.Equal("https://a.b/", url);
    }

    [Fact]
    public void At_FindsTheAddressUnderTheColumnOnly()
    {
        var text = "a https://one.io b https://two.io";

        Assert.Equal("https://one.io", WebLink.At(text, 3));
        Assert.Equal("https://two.io", WebLink.At(text, text.Length - 1));
        Assert.Null(WebLink.At(text, 0));
    }

    [Fact]
    public void ToUri_AddsHttpsToBareWww() =>
        Assert.Equal("https://www.example.org/", WebLink.ToUri("www.example.org")!.AbsoluteUri);
}
