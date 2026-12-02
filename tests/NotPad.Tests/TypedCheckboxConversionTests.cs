using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>Convert Typed Checkboxes to Functions: marker removal, indent and functions, as one span.</summary>
public sealed class TypedCheckboxConversionTests
{
    [Fact]
    public void Convert_OpenAndDone_RemovesMarkerKeepsIndentSetsFunctions()
    {
        var result = TypedCheckboxConversion.Convert(
            ["- [ ] buy milk", "  - [x] call mum  "], [LineFunction.None, LineFunction.None]);

        Assert.NotNull(result);
        Assert.Equal(0, result.FirstLine);
        Assert.Equal(["buy milk", "  call mum  "], result.Lines);
        Assert.Equal([LineFunction.ToDo, LineFunction.Done], result.Functions);
        Assert.Equal(2, result.Converted);
    }

    [Fact]
    public void Convert_StarBulletAndUpperX()
    {
        var result = TypedCheckboxConversion.Convert(["* [X] shipped", "\t* [ ] next"], [LineFunction.None, LineFunction.None]);

        Assert.NotNull(result);
        Assert.Equal(["shipped", "\tnext"], result.Lines);
        Assert.Equal([LineFunction.Done, LineFunction.ToDo], result.Functions);
    }

    [Fact]
    public void Convert_EmptyTodo_BecomesEmptyToDoLine()
    {
        var result = TypedCheckboxConversion.Convert(["- [ ]"], [LineFunction.None]);

        Assert.NotNull(result);
        Assert.Equal([string.Empty], result.Lines);
        Assert.Equal([LineFunction.ToDo], result.Functions);
    }

    [Fact]
    public void Convert_NoCheckboxes_IsNull() =>
        Assert.Null(TypedCheckboxConversion.Convert(["- plain bullet", "-[ ] no space", "text"], [LineFunction.None, LineFunction.None, LineFunction.None]));

    [Fact]
    public void Convert_SpanKeepsUnconvertedLinesAndTheirFunctions()
    {
        var result = TypedCheckboxConversion.Convert(
            ["title", "- [ ] a", "comment", "- [x] b", "tail"],
            [LineFunction.None, LineFunction.None, LineFunction.Comment, LineFunction.None, LineFunction.InProgress]);

        Assert.NotNull(result);
        Assert.Equal(1, result.FirstLine);
        Assert.Equal(["a", "comment", "b"], result.Lines);
        Assert.Equal([LineFunction.ToDo, LineFunction.Comment, LineFunction.Done], result.Functions);
        Assert.Equal(2, result.Converted);
    }

    [Fact]
    public void Convert_OverridesAnExistingFunction()
    {
        var result = TypedCheckboxConversion.Convert(["- [x] done already"], [LineFunction.InReview]);

        Assert.NotNull(result);
        Assert.Equal([LineFunction.Done], result.Functions);
    }
}
