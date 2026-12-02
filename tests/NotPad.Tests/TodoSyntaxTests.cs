using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>Typed Markdown task-line recognition, used by Convert Typed Checkboxes and link anchors.</summary>
/// <remarks>Guards the conversion against matching ordinary text.</remarks>
public sealed class TodoSyntaxTests
{
    [Theory]
    [InlineData("- [ ] buy milk", false, "buy milk", 3)]
    [InlineData("- [x] done", true, "done", 3)]
    [InlineData("- [X] done", true, "done", 3)]
    [InlineData("    * [ ] nested", false, "nested", 7)]
    [InlineData("\t- [ ] tabbed", false, "tabbed", 4)]
    [InlineData("- [ ] ", false, "", 3)]
    [InlineData("- [ ]", false, "", 3)]
    [InlineData("  * [x]", true, "", 5)]
    public void TryParse_TaskLine_IsRecognised(string line, bool isDone, string text, int markColumn)
    {
        Assert.True(TodoSyntax.TryParse(line, out var todo));

        Assert.Equal(new TodoLine(isDone, text, markColumn), todo);
    }

    [Theory]
    [InlineData("-[ ] no space after bullet")]
    [InlineData("- [ ]x no space after mark")]
    [InlineData("- [y] other mark")]
    [InlineData("+ [ ] plus bullet")]
    [InlineData("text - [ ] later")]
    public void TryParse_OrdinaryText_IsNotATodo(string line) =>
        Assert.False(TodoSyntax.TryParse(line, out _));
}
