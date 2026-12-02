using NotPad.Core;
using NotPad.Core.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>Titles derived from a note's first line.</summary>
/// <remarks>
/// Pins the derivation rule; whether a title is automatic is the row's <c>title_is_auto</c> flag.
/// <c>IsDerivedFrom</c> recognises titles the previous rule produced, for migration V7.
/// </remarks>
public sealed class NoteTitleTests
{
    [Theory]
    [InlineData("", AppConstants.UNTITLED_NOTE_TITLE)]
    [InlineData("\n \n\t", AppConstants.UNTITLED_NOTE_TITLE)]
    [InlineData("\n\n  Shopping   list \nmilk", "Shopping list")]
    [InlineData("# Release plan\nsteps", "Release plan")]
    [InlineData("- [ ] call the bank", "call the bank")]
    [InlineData("> quoted first", "quoted first")]
    [InlineData("###", AppConstants.UNTITLED_NOTE_TITLE)]
    [InlineData("#include <stdio.h>", "#include <stdio.h>")]
    [InlineData("#!/bin/bash\necho", "#!/bin/bash")]
    [InlineData("#tag rest", "#tag rest")]
    [InlineData("## Plan", "Plan")]
    [InlineData("####### seven", "####### seven")]
    [InlineData("#\nbody", "body")]
    [InlineData("\u200B\uFEFF \u200D\nReal title", "Real title")]
    public void FromContent_UsesTheFirstMeaningfulLine(string content, string expected) =>
        Assert.Equal(expected, NoteTitle.FromContent(content));

    [Fact]
    public void FromContent_LongLine_IsShortenedAtAWordWithAnEllipsis()
    {
        var title = NoteTitle.FromContent(string.Join(' ', Enumerable.Repeat("word", 40)));

        Assert.True(title.Length <= NoteTitle.MAX_AUTO_TITLE_CHARS, title);
        Assert.EndsWith("…", title);
        Assert.DoesNotContain(" …", title);
    }

    [Fact]
    public void FromContent_LongLine_IsNeverCutInsideAnEmojiSequence()
    {
        // Each family emoji is one text element of eleven UTF-16 units joined by zero-width joiners.
        var family = "\U0001F468\u200D\U0001F469\u200D\U0001F467\u200D\U0001F466";
        var title = NoteTitle.FromContent(string.Concat(Enumerable.Repeat(family, 20)));

        var body = title[..^1];
        Assert.EndsWith("…", title);
        Assert.Equal(0, body.Length % family.Length);
    }

    [Theory]
    [InlineData("#include <stdio.h>", "#include <stdio.h>", true)]
    [InlineData("include <stdio.h>", "#include <stdio.h>", true)]
    [InlineData("My groceries", "milk", false)]
    public void IsDerivedFrom_CurrentOrPreviousRule_RecognisesOnlyDerivedTitles(string title, string content, bool expected) =>
        Assert.Equal(expected, NoteTitle.IsDerivedFrom(title, content));
}
