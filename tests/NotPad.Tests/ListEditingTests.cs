using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>Enter's list continuation, as a pure line rule; a typed checkbox is a plain bullet.</summary>
public sealed class ListEditingTests
{
    [Theory]
    [InlineData("- [ ] x", false, "\n- ")]
    [InlineData("  - [x] y", false, "\n  - ")]
    [InlineData("* [ ] star", false, "\n* ")]
    [InlineData("- [ ]", false, "\n- ")]
    [InlineData("- x", false, "\n- ")]
    [InlineData("  * x", false, "\n  * ")]
    [InlineData("- ", true, "")]
    public void Continue_ListLines(string line, bool endsList, string insert)
    {
        var continuation = ListEditing.Continue(line);

        Assert.NotNull(continuation);
        Assert.Equal(endsList, continuation.Value.EndsList);
        Assert.Equal(insert, continuation.Value.InsertText);
    }

    [Theory]
    [InlineData("plain text")]
    [InlineData("-x")]
    [InlineData("---")]
    [InlineData("")]
    [InlineData("+ not a bullet")]
    public void Continue_OtherLines_ReturnNull(string line) => Assert.Null(ListEditing.Continue(line));
}
