using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>Line function names, groupings and the Ctrl+Enter cycle.</summary>
public sealed class LineFunctionsTests
{
    /// <remarks>
    /// The current functions as letters (n None, t To do, p In progress, r In for review, d Done, c Comment): <see cref="LineFunction"/>
    /// is internal, so a public test method cannot take it.
    /// </remarks>
    [Theory]
    [InlineData("", "t")]
    [InlineData("n", "t")]
    [InlineData("t", "d")]
    [InlineData("d", "n")]
    [InlineData("td", "t")]
    [InlineData("p", "d")]
    [InlineData("r", "d")]
    [InlineData("tpr", "d")]
    [InlineData("pd", "t")]
    [InlineData("tc", "t")]
    [InlineData("c", "t")]
    [InlineData("tt", "d")]
    [InlineData("dd", "n")]
    public void NextInCycle_OpenGoesToDone_DoneToNone_ElseToDo(string current, string expected) =>
        Assert.Equal(Parse(expected[0]), LineFunctions.NextInCycle(current.Select(Parse)));

    [Theory]
    [InlineData((int)LineFunction.None, "None")]
    [InlineData((int)LineFunction.ToDo, "To do")]
    [InlineData((int)LineFunction.InProgress, "In progress")]
    [InlineData((int)LineFunction.InReview, "In for review")]
    [InlineData((int)LineFunction.Done, "Done")]
    [InlineData((int)LineFunction.Comment, "Comment")]
    public void DisplayName_EveryValue(int function, string expected) =>
        Assert.Equal(expected, LineFunctions.DisplayName((LineFunction)function));

    [Fact]
    public void ContinuesOnEnter_OnlyOpenStates()
    {
        Assert.True(LineFunctions.ContinuesOnEnter(LineFunction.ToDo));
        Assert.True(LineFunctions.ContinuesOnEnter(LineFunction.InProgress));
        Assert.True(LineFunctions.ContinuesOnEnter(LineFunction.InReview));
        Assert.False(LineFunctions.ContinuesOnEnter(LineFunction.Done));
        Assert.False(LineFunctions.ContinuesOnEnter(LineFunction.Comment));
        Assert.False(LineFunctions.ContinuesOnEnter(LineFunction.None));
    }

    [Fact]
    public void Groupings_AreInMenuOrder()
    {
        Assert.Equal(
            [LineFunction.ToDo, LineFunction.InProgress, LineFunction.InReview, LineFunction.Done, LineFunction.Comment, LineFunction.Note],
            LineFunctions.MenuOrder);
        Assert.Equal([LineFunction.ToDo, LineFunction.InProgress, LineFunction.InReview, LineFunction.Done], LineFunctions.TodoStates);
        Assert.True(LineFunctions.IsTodoState(LineFunction.Done));
        Assert.False(LineFunctions.IsTodoState(LineFunction.Comment));
        Assert.False(LineFunctions.IsOpen(LineFunction.Done));
    }

    private static LineFunction Parse(char letter) => letter switch
    {
        't' => LineFunction.ToDo,
        'p' => LineFunction.InProgress,
        'r' => LineFunction.InReview,
        'd' => LineFunction.Done,
        'c' => LineFunction.Comment,
        _ => LineFunction.None
    };
}
