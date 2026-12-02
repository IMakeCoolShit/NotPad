using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>Copy with Functions: the readable text for other apps and the private payload NotPad pastes back.</summary>
public sealed class LineFunctionClipboardTests
{
    /// <remarks>The function as its int value: <see cref="LineFunction"/> is internal.</remarks>
    [Theory]
    [InlineData((int)LineFunction.ToDo, "- [ ] buy milk")]
    [InlineData((int)LineFunction.Done, "- [x] buy milk")]
    [InlineData((int)LineFunction.InProgress, "[In progress] buy milk")]
    [InlineData((int)LineFunction.InReview, "[In for review] buy milk")]
    [InlineData((int)LineFunction.Comment, "// buy milk")]
    [InlineData((int)LineFunction.None, "buy milk")]
    public void ToReadableText_PrefixesEveryFunction(int function, string expected) =>
        Assert.Equal(expected, LineFunctionClipboard.ToReadableText(["buy milk"], [(LineFunction)function]));

    [Fact]
    public void ToReadableText_NoFunctions_IsThePlainText() =>
        Assert.Equal("a\nb\n", LineFunctionClipboard.ToReadableText(["a", "b", ""], [LineFunction.None, LineFunction.None, LineFunction.None]));

    [Fact]
    public void Payload_RoundTrip_TextAndFunctions()
    {
        string[] fragments = ["milk", "plain", "call"];
        LineFunction[] functions = [LineFunction.ToDo, LineFunction.None, LineFunction.Done];

        var ok = LineFunctionClipboard.TryParse(LineFunctionClipboard.ToPayload(fragments, functions), out var parsed, out var parsedFunctions);

        Assert.True(ok);
        Assert.Equal(fragments, parsed);
        Assert.Equal(functions, parsedFunctions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2\n\ntext")]
    public void TryParse_NullEmptyOrOtherVersion_IsFalse(string? payload) =>
        Assert.False(LineFunctionClipboard.TryParse(payload, out _, out _));

    [Fact]
    public void TryParse_TextEditedAfterCopy_IsFalse()
    {
        var payload = LineFunctionClipboard.ToPayload(["milk"], [LineFunction.ToDo]);

        Assert.False(LineFunctionClipboard.TryParse(payload.Replace("milk", "eggs", StringComparison.Ordinal), out _, out _));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("1\n0:t:-")]
    [InlineData("1\nnot an entry\ntext")]
    public void TryParse_MalformedSeparators_IsFalse(string payload) =>
        Assert.False(LineFunctionClipboard.TryParse(payload, out _, out _));

    [Fact]
    public void Payload_EmptyFragmentAndBlankLines_RoundTrip()
    {
        string[] fragments = ["", "  ", "x", ""];
        LineFunction[] functions = [LineFunction.ToDo, LineFunction.Comment, LineFunction.None, LineFunction.None];

        var ok = LineFunctionClipboard.TryParse(LineFunctionClipboard.ToPayload(fragments, functions), out var parsed, out var parsedFunctions);

        Assert.True(ok);
        Assert.Equal(fragments, parsed);
        Assert.Equal(functions, parsedFunctions);
    }

    [Fact]
    public void TryParse_NoFunctions_GivesAllNone()
    {
        var ok = LineFunctionClipboard.TryParse(LineFunctionClipboard.ToPayload(["a", "b"], [LineFunction.None, LineFunction.None]), out var parsed, out var functions);

        Assert.True(ok);
        Assert.Equal(["a", "b"], parsed);
        Assert.Equal([LineFunction.None, LineFunction.None], functions);
    }

    [Fact]
    public void TryParse_PayloadOverTheLimit_IsFalseWithoutParsing()
    {
        var payload = LineFunctionClipboard.PAYLOAD_VERSION + "\n\n" + new string('x', LineFunctionClipboard.MAX_PAYLOAD_CHARS);

        Assert.False(LineFunctionClipboard.TryParse(payload, out _, out _));
    }

    [Fact]
    public void TryParse_EntryThatWouldRelocate_IsFalse()
    {
        // A forged payload whose entry points at the wrong one of two identical lines: strict decoding refuses it.
        var encoded = LineFunctionCodec.Encode(["call", "call"], [LineFunction.ToDo, LineFunction.None]);
        var payload = LineFunctionClipboard.PAYLOAD_VERSION + "\n" + encoded!.Replace("0:", "5:", StringComparison.Ordinal) + "\ncall\ncall";

        Assert.False(LineFunctionClipboard.TryParse(payload, out _, out _));
    }
}
