using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Splitting an attachment link into its name and an optional "@ time" moment.</summary>
public sealed class AttachmentLinkParseTests
{
    [Theory]
    [InlineData("Recording1 @ 1:42", "Recording1", 102000)]
    [InlineData("Recording1 @ 01:42", "Recording1", 102000)]
    [InlineData("Clip @ 1:02:03", "Clip", 3723000)]
    [InlineData("A name with spaces @ 0:30", "A name with spaces", 30000)]
    public void ParseLink_ReadsTheNameAndTheMoment(string inner, string name, long ms)
    {
        var (parsedName, positionMs) = AttachmentLink.ParseLink(inner);

        Assert.Equal(name, parsedName);
        Assert.Equal(ms, positionMs);
    }

    [Theory]
    [InlineData("Recording1")]
    [InlineData("Screenshot 2")]
    [InlineData("me@example")]
    [InlineData("note @ later")]
    [InlineData("budget @ 2025")]
    [InlineData("Screenshot1 @ 5")]
    public void ParseLink_WithoutAValidMoment_IsAllName(string inner)
    {
        var (name, positionMs) = AttachmentLink.ParseLink(inner);

        Assert.Equal(inner.Trim(), name);
        Assert.Null(positionMs);
    }

    [Fact]
    public void ParseLink_AMomentWithNoName_StaysWhole()
    {
        // "@ 1:42" alone is not a jump on a nameless attachment; treat the whole thing as the name.
        var (name, positionMs) = AttachmentLink.ParseLink("@ 1:42");

        Assert.Equal("@ 1:42", name);
        Assert.Null(positionMs);
    }
}
