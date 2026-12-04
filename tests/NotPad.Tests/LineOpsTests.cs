using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>The whole-line editor commands, ported to the (line, column) model over an in-memory note.</summary>
public sealed class LineOpsTests
{
    private static InMemoryDocument Doc(params string[] lines) => new(string.Join('\n', lines));

    [Fact]
    public void MoveLines_UpAndDown_ReordersAndReturnsRange()
    {
        var doc = Doc("a", "b", "c", "d");
        var range = LineOps.MoveLines(doc, 2, 2, up: true);
        Assert.Equal((1L, 1L), range);
        Assert.Equal("a\nc\nb\nd", doc.GetFullText());

        var back = LineOps.MoveLines(doc, 1, 1, up: false);
        Assert.Equal((2L, 2L), back);
        Assert.Equal("a\nb\nc\nd", doc.GetFullText());
    }

    [Fact]
    public void MoveLines_NoOpAtEdges()
    {
        var doc = Doc("a", "b");
        Assert.Equal((0L, 0L), LineOps.MoveLines(doc, 0, 0, up: true));
        Assert.Equal("a\nb", doc.GetFullText());
        Assert.Equal((1L, 1L), LineOps.MoveLines(doc, 1, 1, up: false));
        Assert.Equal("a\nb", doc.GetFullText());
    }

    [Fact]
    public void DuplicateLines_CopiesBelow_ReturnsCopyRange()
    {
        var doc = Doc("x", "y", "z");
        var copy = LineOps.DuplicateLines(doc, 0, 1);
        Assert.Equal((2L, 3L), copy);
        Assert.Equal("x\ny\nx\ny\nz", doc.GetFullText());
    }

    [Fact]
    public void DeleteLines_RemovesAndReturnsCaretLine()
    {
        var doc = Doc("a", "b", "c");
        var caret = LineOps.DeleteLines(doc, 1, 2);
        Assert.Equal("a", doc.GetFullText());
        Assert.Equal(0L, caret);
    }

    [Fact]
    public void JoinLines_CollapsesToOneSpace()
    {
        var doc = Doc("hello   ", "   world", "!");
        LineOps.JoinLines(doc, 0, 2);
        Assert.Equal("hello world !", doc.GetFullText());
    }

    [Fact]
    public void JoinLines_SingleLineJoinsWithNext()
    {
        var doc = Doc("one", "two", "three");
        LineOps.JoinLines(doc, 0, 0);
        Assert.Equal("one two\nthree", doc.GetFullText());
    }

    [Fact]
    public void JoinLines_BlankLineNoDoubleSpace()
    {
        var doc = Doc("a", "", "b");
        LineOps.JoinLines(doc, 0, 2);
        Assert.Equal("ab", doc.GetFullText());
    }

    [Fact]
    public void SortLines_CaseInsensitiveThenOrdinal()
    {
        var doc = Doc("banana", "Apple", "apple", "Cherry");
        LineOps.SortLines(doc, 0, 3);
        Assert.Equal("Apple\napple\nbanana\nCherry", doc.GetFullText());
    }

    [Fact]
    public void SortLines_SingleLineSortsWholeDocument()
    {
        var doc = Doc("c", "a", "b");
        LineOps.SortLines(doc, 1, 1);   // one line selected -> sort everything
        Assert.Equal("a\nb\nc", doc.GetFullText());
    }

    [Fact]
    public void RemoveDuplicateLines_KeepsFirstOccurrenceInOrder()
    {
        var doc = Doc("b", "a", "b", "A", "a", "c");
        var removed = LineOps.RemoveDuplicateLines(doc, 0, 0);   // one line selected -> whole document
        Assert.Equal(2, removed);
        Assert.Equal("b\na\nA\nc", doc.GetFullText());
    }

    [Fact]
    public void RemoveDuplicateLines_OnlyTouchesTheRange()
    {
        var doc = Doc("x", "x", "y", "y", "x");
        LineOps.RemoveDuplicateLines(doc, 2, 4);
        Assert.Equal("x\nx\ny\nx", doc.GetFullText());
    }

    [Fact]
    public void TrimTrailingWhitespace_TrimsAndCounts()
    {
        var doc = Doc("a  ", "b", "c\t");
        var changed = LineOps.TrimTrailingWhitespace(doc);
        Assert.Equal(2, changed);
        Assert.Equal("a\nb\nc", doc.GetFullText());
    }

    [Fact]
    public void ToggleLinePrefix_AddsThenRemoves()
    {
        var doc = Doc("    int x;", "    int y;");
        LineOps.ToggleLinePrefix(doc, 0, 1, "// ");
        Assert.Equal("    // int x;\n    // int y;", doc.GetFullText());   // after indent, toggle back

        LineOps.ToggleLinePrefix(doc, 0, 1, "// ");
        Assert.Equal("    int x;\n    int y;", doc.GetFullText());
    }

    [Fact]
    public void ToggleLinePrefix_LeavesBlankLinesAlone()
    {
        var doc = Doc("code", "", "more");
        LineOps.ToggleLinePrefix(doc, 0, 2, "// ");
        Assert.Equal("// code\n\n// more", doc.GetFullText());
    }

    [Fact]
    public void RenameLinks_ReplacesAllOccurrences()
    {
        var doc = Doc("see [old] and [old]", "keep this", "another [old]");
        var count = LineOps.RenameLinks(doc, "old", "new");
        Assert.Equal(3, count);
        Assert.Equal("see [new] and [new]\nkeep this\nanother [new]", doc.GetFullText());
    }

    [Fact]
    public void RenameLinks_KeepsTheMomentAfterTheName()
    {
        var doc = Doc("play [Standup @ 01:42] and [Standup]", "not [Standup notes] or [[Standup]]");
        var count = LineOps.RenameLinks(doc, "Standup", "Daily");
        Assert.Equal(2, count);
        Assert.Equal("play [Daily @ 01:42] and [Daily]\nnot [Standup notes] or [[Standup]]", doc.GetFullText());
    }

    [Fact]
    public void RenameLinks_NoMatchIsNoOp()
    {
        var doc = Doc("nothing here");
        Assert.Equal(0, LineOps.RenameLinks(doc, "x", "y"));
        Assert.Equal("nothing here", doc.GetFullText());
    }

    [Fact]
    public void ChangeCase_Rewrites()
    {
        Assert.Equal("HELLO WORLD", LineOps.ChangeCase("hello world", LineOps.CaseMode.Upper));
        Assert.Equal("hello", LineOps.ChangeCase("HELLO", LineOps.CaseMode.Lower));
        Assert.Equal("Hello World", LineOps.ChangeCase("hello world", LineOps.CaseMode.Title));
    }

    [Fact]
    public void WordAt_FindsWordBounds()
    {
        Assert.Equal((6, 5), LineOps.WordAt("hello world", 8));   // inside "world"
        Assert.Equal((0, 5), LineOps.WordAt("hello world", 5));   // just after "hello"
        Assert.Equal((1, 0), LineOps.WordAt("   spaced", 1));     // in whitespace -> empty range at caret
    }

    [Fact]
    public void Commands_AreSingleUndoStep()
    {
        var doc = Doc("a", "b", "c");
        LineOps.MoveLines(doc, 0, 0, up: false);
        Assert.Equal("b\na\nc", doc.GetFullText());
        doc.Undo();
        Assert.Equal("a\nb\nc", doc.GetFullText());
    }

    private static InMemoryDocument WithFunctions(string[] lines, LineFunction[] functions)
    {
        var doc = Doc(lines);
        doc.SetFunctions(0, functions);
        doc.ClearUndo();
        return doc;
    }

    [Fact]
    public void MoveLines_Up_And_Down_CarryFunctions()
    {
        var doc = WithFunctions(["a", "b", "c"], [LineFunction.None, LineFunction.ToDo, LineFunction.None]);

        LineOps.MoveLines(doc, 1, 1, up: true);
        Assert.Equal("b\na\nc", doc.GetFullText());
        Assert.Equal([LineFunction.ToDo, LineFunction.None, LineFunction.None], doc.Functions);

        LineOps.MoveLines(doc, 0, 0, up: false);
        LineOps.MoveLines(doc, 1, 1, up: false);
        Assert.Equal("a\nc\nb", doc.GetFullText());
        Assert.Equal([LineFunction.None, LineFunction.None, LineFunction.ToDo], doc.Functions);
    }

    [Fact]
    public void DuplicateLines_CopyGetsTheFunction()
    {
        var doc = WithFunctions(["a", "b"], [LineFunction.Done, LineFunction.None]);

        LineOps.DuplicateLines(doc, 0, 0);

        Assert.Equal("a\na\nb", doc.GetFullText());
        Assert.Equal([LineFunction.Done, LineFunction.Done, LineFunction.None], doc.Functions);
    }

    [Fact]
    public void SortLines_FunctionsFollowTheirText()
    {
        var doc = WithFunctions(["c", "a", "b"], [LineFunction.ToDo, LineFunction.None, LineFunction.Comment]);

        LineOps.SortLines(doc, 0, 2);

        Assert.Equal("a\nb\nc", doc.GetFullText());
        Assert.Equal([LineFunction.None, LineFunction.Comment, LineFunction.ToDo], doc.Functions);
    }

    [Fact]
    public void RemoveDuplicateLines_KeptLineTakesFirstFunctionElseFirstNonNone()
    {
        var doc = WithFunctions(
            ["a", "b", "a", "b", "a"],
            [LineFunction.ToDo, LineFunction.None, LineFunction.Done, LineFunction.InReview, LineFunction.Comment]);

        LineOps.RemoveDuplicateLines(doc, 0, 4);

        Assert.Equal("a\nb", doc.GetFullText());
        Assert.Equal([LineFunction.ToDo, LineFunction.InReview], doc.Functions);
    }

    [Fact]
    public void JoinLines_KeepsUpperElseLower()
    {
        var upper = WithFunctions(["a", "b"], [LineFunction.ToDo, LineFunction.Done]);
        LineOps.JoinLines(upper, 0, 1);
        Assert.Equal([LineFunction.ToDo], upper.Functions);

        var lower = WithFunctions(["a", "b"], [LineFunction.None, LineFunction.Done]);
        LineOps.JoinLines(lower, 0, 1);
        Assert.Equal("a b", lower.GetFullText());
        Assert.Equal([LineFunction.Done], lower.Functions);
    }

    [Fact]
    public void DeleteLines_RemovesTheirFunctions()
    {
        var doc = WithFunctions(["a", "b", "c"], [LineFunction.None, LineFunction.ToDo, LineFunction.Done]);

        LineOps.DeleteLines(doc, 1, 1);

        Assert.Equal([LineFunction.None, LineFunction.Done], doc.Functions);
        Assert.Equal(1, doc.FunctionCount);
    }

    [Fact]
    public void TrimTrailingWhitespace_KeepsFunctions()
    {
        var doc = WithFunctions(["a  ", "b\t"], [LineFunction.ToDo, LineFunction.Comment]);

        LineOps.TrimTrailingWhitespace(doc);

        Assert.Equal("a\nb", doc.GetFullText());
        Assert.Equal([LineFunction.ToDo, LineFunction.Comment], doc.Functions);
    }
}
