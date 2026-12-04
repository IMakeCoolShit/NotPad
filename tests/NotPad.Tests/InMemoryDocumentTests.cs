using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>The in-memory document backs a normal note in the one editor: edits, undo/redo and an exact round-trip.</summary>
public sealed class InMemoryDocumentTests
{
    [Fact]
    public void RoundTrips_ContentExactly()
    {
        Assert.Equal("a\nb\nc", new InMemoryDocument("a\nb\nc").GetFullText());
        Assert.Equal("a\nb\n", new InMemoryDocument("a\nb\n").GetFullText());
        Assert.Equal(string.Empty, new InMemoryDocument(string.Empty).GetFullText());
        Assert.Equal("x\r\ny", new InMemoryDocument("x\r\ny").GetFullText());   // CRLF preserved
    }

    [Fact]
    public void Splits_ContentIntoLines()
    {
        var doc = new InMemoryDocument("first\nsecond\nthird");
        Assert.Equal(3, doc.LineCount);
        Assert.Equal("second", doc.GetLine(1));
        Assert.Equal(6, doc.GetLineLength(1));
        Assert.False(doc.IsModified);
    }

    [Fact]
    public void InsertText_SingleLine_MovesCaret()
    {
        var doc = new InMemoryDocument("hello world");
        var (line, col) = doc.InsertText(0, 5, "XYZ");
        Assert.Equal("helloXYZ world", doc.GetLine(0));
        Assert.Equal((0L, 8), (line, col));
        Assert.True(doc.IsModified);
    }

    [Fact]
    public void InsertText_Multiline_AddsLines()
    {
        var doc = new InMemoryDocument("ab");
        var (line, col) = doc.InsertText(0, 1, "1\n2\n3");
        Assert.Equal(3, doc.LineCount);
        Assert.Equal("a1", doc.GetLine(0));
        Assert.Equal("2", doc.GetLine(1));
        Assert.Equal("3b", doc.GetLine(2));
        Assert.Equal((2L, 1), (line, col));
    }

    [Fact]
    public void DeleteRange_AcrossLines_JoinsThem()
    {
        var doc = new InMemoryDocument("hello\nbeautiful\nworld");
        var (line, col) = doc.DeleteRange(0, 2, 2, 3);
        Assert.Equal("held", doc.GetLine(0));
        Assert.Equal(1, doc.LineCount);
        Assert.Equal((0L, 2), (line, col));
    }

    [Fact]
    public void GetTextRange_ReturnsSelection()
    {
        var doc = new InMemoryDocument("hello\nworld");
        Assert.Equal("lo\nwo", doc.GetTextRange(0, 3, 1, 2, 1000));
        Assert.Equal("ell", doc.GetTextRange(0, 1, 0, 4, 1000));
    }

    [Fact]
    public void Undo_Redo_RestoreContent()
    {
        var doc = new InMemoryDocument("start");
        doc.InsertText(0, 5, " end");
        Assert.Equal("start end", doc.GetLine(0));
        Assert.True(doc.CanUndo);

        doc.Undo();
        Assert.Equal("start", doc.GetLine(0));
        Assert.False(doc.IsModified);
        Assert.True(doc.CanRedo);

        doc.Redo();
        Assert.Equal("start end", doc.GetLine(0));
        Assert.True(doc.IsModified);
    }

    [Fact]
    public void Indent_Outdent_RoundTrip()
    {
        var doc = new InMemoryDocument("one\ntwo\nthree");
        doc.IndentLines(0, 2, "    ");
        Assert.Equal("    one", doc.GetLine(0));
        Assert.Equal("    three", doc.GetLine(2));

        doc.OutdentLines(0, 2, 4);
        Assert.Equal("one", doc.GetLine(0));
        Assert.Equal("three", doc.GetLine(2));
    }

    [Fact]
    public void Outdent_RemovesTab()
    {
        var doc = new InMemoryDocument("\tindented");
        doc.OutdentLines(0, 0, 4);
        Assert.Equal("indented", doc.GetLine(0));
    }

    [Fact]
    public void EditThenGetFullText_ReflectsChanges()
    {
        var doc = new InMemoryDocument("line1\nline2\n");
        doc.InsertText(1, 5, " edited");
        Assert.Equal("line1\nline2 edited\n", doc.GetFullText());   // trailing newline preserved
    }

    [Fact]
    public void TrailingNewline_IsARealFinalLine_AndCanBeEditedAway()
    {
        var doc = new InMemoryDocument("abc\n");
        Assert.Equal(2, doc.LineCount);              // "abc" plus an empty final line
        Assert.Equal("abc\n", doc.GetFullText());

        doc.DeleteRange(0, 0, 1, 0);                 // select-all delete
        Assert.Equal(string.Empty, doc.GetFullText());   // no stray trailing newline left behind
        Assert.Equal(1, doc.LineCount);
    }

    [Fact]
    public void TrailingNewline_AppearsWhenTypedAtEnd()
    {
        var doc = new InMemoryDocument("abc");
        doc.InsertText(0, 3, "\n");                  // Enter at end of the last line
        Assert.Equal("abc\n", doc.GetFullText());
        Assert.Equal(2, doc.LineCount);
    }

    [Fact]
    public void PreservesCrlf_OnRoundTrip()
    {
        var doc = new InMemoryDocument("a\r\nb\r\nc");
        Assert.Equal("a\r\nb\r\nc", doc.GetFullText());   // CRLF detected and re-emitted

        doc.InsertText(1, 1, "X");
        Assert.Equal("a\r\nbX\r\nc", doc.GetFullText());
    }

    [Fact]
    public void WriteTextTo_MatchesGetFullText()
    {
        foreach (var content in new[] { "a\nb\nc", "a\r\nb\r\n", "single", string.Empty })
        {
            var doc = new InMemoryDocument(content);
            using var writer = new System.IO.StringWriter();
            doc.WriteTextTo(writer);
            Assert.Equal(doc.GetFullText(), writer.ToString());
        }
    }

    [Fact]
    public void CharCount_TracksSavedLength()
    {
        var doc = new InMemoryDocument("ab\ncd");            // 2 + 1 + 2
        Assert.Equal(5, doc.CharCount);

        doc.InsertText(0, 2, "X");                           // "abX\ncd"
        Assert.Equal(6, doc.CharCount);

        var crlf = new InMemoryDocument("ab\r\ncd");         // 2 + 2 + 2
        Assert.Equal(6, crlf.CharCount);
        Assert.Equal(crlf.GetFullText().Length, crlf.CharCount);
    }

    [Fact]
    public void OffsetPosition_RoundTrips()
    {
        var doc = new InMemoryDocument("hello\nworld\n");
        Assert.Equal((0L, 0), doc.OffsetToPosition(0));
        Assert.Equal((0L, 5), doc.OffsetToPosition(5));     // end of first line
        Assert.Equal((1L, 0), doc.OffsetToPosition(6));     // just past the newline
        Assert.Equal((1L, 3), doc.OffsetToPosition(9));

        Assert.Equal(0, doc.PositionToOffset(0, 0));
        Assert.Equal(6, doc.PositionToOffset(1, 0));
        Assert.Equal(9, doc.PositionToOffset(1, 3));

        // Every real caret offset round-trips (a doc with no trailing newline has no phantom line,
        // so its last addressable offset is exactly CharCount).
        var flat = new InMemoryDocument("hello\nworld");
        for (var offset = 0; offset <= flat.CharCount; offset++)
        {
            var (line, col) = flat.OffsetToPosition(offset);
            Assert.Equal(offset, flat.PositionToOffset(line, col));
        }
    }

    [Fact]
    public void OffsetToPosition_ClampsOutOfRange()
    {
        var doc = new InMemoryDocument("abc");
        Assert.Equal((0L, 0), doc.OffsetToPosition(-5));
        Assert.Equal((0L, 3), doc.OffsetToPosition(999));
    }

    [Fact]
    public void Reset_ReloadsWithoutHistoryOrChangedEvent()
    {
        var doc = new InMemoryDocument("old");
        doc.InsertText(0, 3, "!");
        Assert.True(doc.CanUndo);

        var raised = false;
        doc.Changed += (_, _) => raised = true;
        doc.Reset("brand new\ntext");

        Assert.False(raised);                    // a load is not an edit
        Assert.False(doc.CanUndo);
        Assert.False(doc.IsModified);
        Assert.Equal("brand new\ntext", doc.GetFullText());
    }

    [Fact]
    public void ClearUndo_KeepsTextDropsHistory()
    {
        var doc = new InMemoryDocument("text");
        doc.InsertText(0, 4, "!");
        doc.ClearUndo();
        Assert.False(doc.CanUndo);
        Assert.False(doc.IsModified);
        Assert.Equal("text!", doc.GetFullText());
    }

    [Fact]
    public void ReplaceLines_IsOneUndoableStep()
    {
        var doc = new InMemoryDocument("a\nb\nc\nd");
        doc.ReplaceLines(1, 2, ["X", "Y", "Z"]);
        Assert.Equal("a\nX\nY\nZ\nd", doc.GetFullText());

        doc.Undo();
        Assert.Equal("a\nb\nc\nd", doc.GetFullText());
    }

    [Fact]
    public void ComputeContentHash_StableAndReflectsRevert()
    {
        var a = new InMemoryDocument("hello\nworld");
        var b = new InMemoryDocument("hello\nworld");
        Assert.Equal(a.ComputeContentHash(), b.ComputeContentHash());   // same content -> same hash

        var original = a.ComputeContentHash();
        a.InsertText(0, 5, "X");
        Assert.NotEqual(original, a.ComputeContentHash());              // edit changes it

        a.DeleteRange(0, 5, 0, 6);                                      // manual revert
        Assert.Equal("hello\nworld", a.GetFullText());
        Assert.Equal(original, a.ComputeContentHash());                // back to the saved signature
    }

    [Fact]
    public void Changed_FiresOnEditNotOnConstruction()
    {
        var doc = new InMemoryDocument("start");   // ctor must not need a subscriber
        var count = 0;
        doc.Changed += (_, _) => count++;

        doc.InsertText(0, 5, "!");
        doc.Undo();
        doc.Redo();
        Assert.Equal(3, count);
    }

    [Fact]
    public void InsertWithHook_RunsOnUndoAndOnRedo_ExactlyOnce_ForThatEdit()
    {
        var doc = new InMemoryDocument("start");
        var undone = 0;
        var redone = 0;

        doc.InsertText(0, 5, "!", onUndo: () => undone++, onRedo: () => redone++);
        Assert.Equal("start!", doc.GetFullText());
        Assert.Equal(0, undone);
        Assert.Equal(0, redone);

        doc.Undo();                       // reverses the text AND fires the bundled undo
        Assert.Equal("start", doc.GetFullText());
        Assert.Equal(1, undone);
        Assert.Equal(0, redone);

        doc.Redo();                       // replays the text AND fires the bundled redo
        Assert.Equal("start!", doc.GetFullText());
        Assert.Equal(1, undone);
        Assert.Equal(1, redone);

        doc.Undo();                       // hooks still travel with the edit across the stacks
        Assert.Equal(2, undone);
        Assert.Equal(1, redone);
    }

    [Fact]
    public void InsertWithHook_HookOnlyFiresForItsOwnEdit()
    {
        var doc = new InMemoryDocument("a");
        var fired = 0;

        doc.InsertText(0, 1, "b", onUndo: () => fired++, onRedo: () => fired++);   // hooked edit
        doc.InsertText(0, 2, "c");                                                 // plain edit on top

        doc.Undo();                       // undoes the plain "c" — no hook
        Assert.Equal(0, fired);
        doc.Undo();                       // undoes the hooked "b" — hook fires
        Assert.Equal(1, fired);
    }

    private const LineFunction NONE = LineFunction.None;
    private const LineFunction TODO = LineFunction.ToDo;
    private const LineFunction DONE = LineFunction.Done;

    /// <summary>A document whose lines carry <paramref name="functions"/>, with no undo history.</summary>
    private static InMemoryDocument WithFunctions(string content, params LineFunction[] functions)
    {
        var doc = new InMemoryDocument(content);
        doc.SetFunctions(0, functions);
        doc.ClearUndo();
        return doc;
    }

    [Fact]
    public void NewDocument_HasNoFunctions()
    {
        var doc = new InMemoryDocument("a\nb");

        Assert.Equal(0, doc.FunctionCount);
        Assert.Equal([NONE, NONE], doc.Functions);
        Assert.Null(doc.EncodeFunctions());
        Assert.Equal(NONE, doc.GetFunction(5));
    }

    [Fact]
    public void Constructor_DecodesStoredFunctions()
    {
        var encoded = LineFunctionCodec.Encode(["a", "task"], [NONE, TODO]);

        var doc = new InMemoryDocument("new\na\ntask", encoded);

        Assert.Equal([NONE, NONE, TODO], doc.Functions);
        Assert.Equal(1, doc.FunctionCount);
    }

    [Fact]
    public void SetFunctions_IsOneUndoStepWithoutTextChange()
    {
        var doc = new InMemoryDocument("a\nb");
        var changes = 0;
        doc.Changed += (_, _) => changes++;

        Assert.True(doc.SetFunctions(0, [TODO, DONE]));

        Assert.Equal("a\nb", doc.GetFullText());
        Assert.Equal([TODO, DONE], doc.Functions);
        Assert.False(doc.LastChangeTouchedText);
        Assert.Equal(1, changes);

        doc.Undo();
        Assert.Equal([NONE, NONE], doc.Functions);
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public void SetFunctions_Unchanged_ReturnsFalseAndAddsNoStep()
    {
        var doc = WithFunctions("a\nb", TODO, NONE);

        Assert.False(doc.SetFunctions(0, [TODO, NONE]));
        Assert.False(doc.CanUndo);
        Assert.Throws<ArgumentOutOfRangeException>(() => doc.SetFunctions(1, [TODO, TODO]));
    }

    [Fact]
    public void InsertText_EnterMidLine_UpperKeepsNewLineNone()
    {
        var doc = WithFunctions("hello world", TODO);

        doc.InsertText(0, 5, "\n");

        Assert.Equal("hello\n world", doc.GetFullText());
        Assert.Equal([TODO, NONE], doc.Functions);
    }

    [Fact]
    public void InsertText_EnterAtEnd_NewLineNone()
    {
        var doc = WithFunctions("task", TODO);

        doc.InsertText(0, 4, "\n");

        Assert.Equal([TODO, NONE], doc.Functions);
    }

    [Fact]
    public void InsertText_EnterAtColumnZero_FunctionMovesDown()
    {
        var doc = WithFunctions("task", TODO);

        doc.InsertText(0, 0, "\n");

        Assert.Equal("\ntask", doc.GetFullText());
        Assert.Equal([NONE, TODO], doc.Functions);
    }

    [Fact]
    public void InsertText_PasteSeveralLines_OnlyTheOriginalLineKeepsIt()
    {
        var doc = WithFunctions("ab", DONE);

        doc.InsertText(0, 1, "x\ny\nz");

        Assert.Equal("ax\ny\nzb", doc.GetFullText());
        Assert.Equal([DONE, NONE, NONE], doc.Functions);
    }

    [Fact]
    public void InsertText_OnEmptyFunctionLine_FirstLineKeepsIt()
    {
        var doc = WithFunctions("a\n", NONE, TODO);

        doc.InsertText(1, 0, "jot\n");

        Assert.Equal("a\njot\n", doc.GetFullText());
        Assert.Equal([NONE, TODO, NONE], doc.Functions);
    }

    /// <remarks>Functions as their int values: <see cref="LineFunction"/> is internal, a public test method's parameters cannot be.</remarks>
    [Theory]
    [InlineData((int)LineFunction.ToDo, (int)LineFunction.None, (int)LineFunction.ToDo)]
    [InlineData((int)LineFunction.None, (int)LineFunction.Done, (int)LineFunction.Done)]
    [InlineData((int)LineFunction.ToDo, (int)LineFunction.Done, (int)LineFunction.ToDo)]
    public void DeleteRange_Join_KeepsUpperElseLower(int upper, int lower, int expected)
    {
        var doc = WithFunctions("ab\ncd", (LineFunction)upper, (LineFunction)lower);

        doc.DeleteRange(0, 2, 1, 0);   // Delete at the end of the first line

        Assert.Equal("abcd", doc.GetFullText());
        Assert.Equal([(LineFunction)expected], doc.Functions);
    }

    [Fact]
    public void DeleteRange_WholeUpperLineSelected_LowerKeepsItsOwn()
    {
        var doc = WithFunctions("ab\ncd", TODO, DONE);

        doc.DeleteRange(0, 0, 1, 0);

        Assert.Equal("cd", doc.GetFullText());
        Assert.Equal([DONE], doc.Functions);
    }

    [Fact]
    public void DeleteRange_MiddleLinesFunctions_AreDropped()
    {
        var doc = WithFunctions("a\nb\nc\nd", NONE, TODO, DONE, NONE);

        doc.DeleteRange(0, 1, 3, 0);

        Assert.Equal("ad", doc.GetFullText());
        Assert.Equal([NONE], doc.Functions);
        Assert.Equal(0, doc.FunctionCount);
    }

    [Fact]
    public void DeleteRange_WholeLineDownward_NextLineKeepsNone()
    {
        // Home, Shift+Down, Delete on "buy milk": the To do goes with its line.
        var doc = WithFunctions("buy milk\nNotes", TODO, NONE);

        doc.DeleteRange(0, 0, 1, 0);

        Assert.Equal("Notes", doc.GetFullText());
        Assert.Equal([NONE], doc.Functions);
    }

    [Fact]
    public void DeleteRange_WholeLineUpward_PreviousLineKeepsItsOwn()
    {
        // From the end of the line above to the end of the To do line: the line above keeps its own function.
        var doc = WithFunctions("Notes\nbuy milk\nafter", NONE, TODO, NONE);

        doc.DeleteRange(0, 5, 1, 8);

        Assert.Equal("Notes\nafter", doc.GetFullText());
        Assert.Equal([NONE, NONE], doc.Functions);
    }

    [Fact]
    public void DeleteRange_BlankToDoLineRemoved_NeitherNeighbourGetsIt()
    {
        var doc = WithFunctions("one\n\ntwo", NONE, TODO, NONE);

        doc.DeleteRange(1, 0, 2, 0);   // Delete on the blank line

        Assert.Equal("one\ntwo", doc.GetFullText());
        Assert.Equal([NONE, NONE], doc.Functions);

        var backspace = WithFunctions("one\n\ntwo", NONE, TODO, NONE);
        backspace.DeleteRange(0, 3, 1, 0);   // Backspace at the start of the blank line

        Assert.Equal("one\ntwo", backspace.GetFullText());
        Assert.Equal([NONE, NONE], backspace.Functions);
    }

    [Fact]
    public void DeleteRange_PartOfBothLines_UpperFunctionWins()
    {
        var doc = WithFunctions("buy milk\nNotes", TODO, DONE);

        doc.DeleteRange(0, 3, 1, 2);

        Assert.Equal("buytes", doc.GetFullText());
        Assert.Equal([TODO], doc.Functions);
    }

    [Fact]
    public void DeleteThenInsert_PasteOverWholeLines_NoFunctionLands()
    {
        // An ordinary multi-line paste over a whole-line selection: delete, then insert.
        var doc = WithFunctions("buy milk\ncall bank\nNotes", TODO, DONE, NONE);

        doc.DeleteRange(0, 0, 2, 0);
        doc.InsertText(0, 0, "x\ny\n");

        Assert.Equal("x\ny\nNotes", doc.GetFullText());
        Assert.Equal([NONE, NONE, NONE], doc.Functions);
    }

    [Fact]
    public void ReplaceRange_OneSegmentOverWholeLine_NoFunctionLands()
    {
        var doc = WithFunctions("buy milk\nNotes", TODO, NONE);

        doc.ReplaceRange(0, 0, 1, 0, ["x"], [NONE]);

        Assert.Equal("xNotes", doc.GetFullText());
        Assert.Equal([NONE], doc.Functions);
    }

    [Fact]
    public void InsertText_EnterAfterIndentation_FunctionMovesDownWithTheText()
    {
        var doc = WithFunctions("    task", TODO);

        doc.InsertText(0, 4, "\n");

        Assert.Equal("    \ntask", doc.GetFullText());
        Assert.Equal([NONE, TODO], doc.Functions);
    }

    [Fact]
    public void InsertText_EnterBeforeTrailingSpaces_FunctionStays()
    {
        var doc = WithFunctions("task  ", TODO);

        doc.InsertText(0, 4, "\n");

        Assert.Equal([TODO, NONE], doc.Functions);
    }

    [Fact]
    public void ReplaceLines_SameCount_KeepsPerIndex()
    {
        var doc = WithFunctions("a\nb", TODO, DONE);

        doc.ReplaceLines(0, 2, ["A", "B"]);

        Assert.Equal([TODO, DONE], doc.Functions);
    }

    [Fact]
    public void ReplaceLines_OneToMany_FirstKeeps()
    {
        var doc = WithFunctions("a", TODO);

        doc.ReplaceLines(0, 1, ["x", "y", "z"]);

        Assert.Equal([TODO, NONE, NONE], doc.Functions);
    }

    [Fact]
    public void ReplaceLines_ManyToOne_FirstNonNone()
    {
        var doc = WithFunctions("a\nb\nc", NONE, DONE, TODO);

        doc.ReplaceLines(0, 3, ["abc"]);

        Assert.Equal([DONE], doc.Functions);
    }

    [Fact]
    public void ReplaceLines_WithFunctions_UsesThem()
    {
        var doc = WithFunctions("a\nb", TODO, NONE);

        doc.ReplaceLines(0, 2, ["b", "a"], [NONE, TODO]);

        Assert.Equal("b\na", doc.GetFullText());
        Assert.Equal([NONE, TODO], doc.Functions);
        Assert.True(doc.LastChangeTouchedText);
    }

    [Fact]
    public void ReplaceLines_WithFunctions_CountMismatch_Throws()
    {
        var doc = new InMemoryDocument("a");

        var error = Assert.Throws<ArgumentException>(() => doc.ReplaceLines(0, 1, ["x", "y"], [TODO]));

        Assert.Equal("newFunctions", error.ParamName);
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public void Undo_DeletedFunctionLine_RestoresItsFunction()
    {
        var doc = WithFunctions("a\nb\nc", NONE, TODO, NONE);

        doc.ReplaceLines(1, 1, []);
        Assert.Equal([NONE, NONE], doc.Functions);

        doc.Undo();

        Assert.Equal("a\nb\nc", doc.GetFullText());
        Assert.Equal([NONE, TODO, NONE], doc.Functions);
        Assert.Equal(1, doc.FunctionCount);
    }

    [Fact]
    public void Redo_ReappliesFunctions()
    {
        var doc = new InMemoryDocument("a\nb");
        doc.SetFunctions(1, [DONE]);
        doc.Undo();

        doc.Redo();

        Assert.Equal([NONE, DONE], doc.Functions);
        Assert.Equal(1, doc.FunctionCount);
    }

    [Fact]
    public void LastChangeTouchedText_TextVsFunctionOnly_AndAcrossUndoRedo()
    {
        var doc = new InMemoryDocument("a");

        doc.InsertText(0, 1, "b");
        Assert.True(doc.LastChangeTouchedText);

        doc.SetFunctions(0, [TODO]);
        Assert.False(doc.LastChangeTouchedText);

        doc.Undo();
        Assert.False(doc.LastChangeTouchedText);
        doc.Undo();
        Assert.True(doc.LastChangeTouchedText);
        doc.Redo();
        Assert.True(doc.LastChangeTouchedText);
        doc.Redo();
        Assert.False(doc.LastChangeTouchedText);
    }

    [Fact]
    public void Reset_WithFunctions_ClearsUndo()
    {
        var doc = new InMemoryDocument("a");
        doc.InsertText(0, 1, "b");

        doc.Reset("x\ny", (IReadOnlyList<LineFunction>)[NONE, DONE]);

        Assert.False(doc.CanUndo);
        Assert.Equal([NONE, DONE], doc.Functions);
        Assert.Throws<ArgumentException>(() => doc.Reset("x", (IReadOnlyList<LineFunction>)[NONE, DONE]));

        doc.Reset("plain");
        Assert.Equal(0, doc.FunctionCount);
    }

    [Fact]
    public void FunctionCount_TracksEdits()
    {
        var doc = new InMemoryDocument("a\nb\nc");

        doc.SetFunctions(0, [TODO, DONE, NONE]);
        Assert.Equal(2, doc.FunctionCount);

        doc.DeleteRange(0, 1, 1, 1);   // join a and b: one function survives
        Assert.Equal(1, doc.FunctionCount);

        doc.InsertText(0, 0, "x\n");
        Assert.Equal(1, doc.FunctionCount);

        doc.Undo();
        doc.Undo();
        Assert.Equal(2, doc.FunctionCount);
    }

    [Fact]
    public void EncodeFunctions_RoundTripsThroughReset()
    {
        var doc = WithFunctions("a\n\nc", TODO, LineFunction.Comment, DONE);
        var encoded = doc.EncodeFunctions();

        var copy = new InMemoryDocument(string.Empty);
        copy.Reset(doc.GetFullText(), encoded);

        Assert.Equal(doc.Functions, copy.Functions);
        Assert.True(copy.HasSameFunctions(doc.Functions));
        Assert.False(copy.HasSameFunctions(null));
    }

    [Fact]
    public void TenThousandLines_SpliceAndEncode_StayAligned()
    {
        const int lines = 10_000;
        var doc = new InMemoryDocument(string.Join('\n', Enumerable.Range(0, lines).Select(i => "line " + i)));
        for (var i = 0; i < lines; i += 100)
        {
            doc.SetFunctions(i, [TODO]);
        }

        doc.InsertText(0, 0, "head\n");
        doc.DeleteRange(500, 0, 600, 0);

        Assert.Equal(doc.LineCount, doc.Functions.Count);
        Assert.Equal(doc.Functions.Count(function => function != NONE), doc.FunctionCount);
        var decoded = LineFunctionCodec.Decode(doc.EncodeFunctions(), doc.Lines, out var exact);
        Assert.True(exact);
        Assert.Equal(doc.Functions, decoded);
        for (var i = 0; i < doc.LineCount; i++)
        {
            if (doc.GetFunction(i) != NONE)
            {
                var number = int.Parse(doc.GetLine(i)["line ".Length..], System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(0, number % 100);
            }
        }
    }

    [Fact]
    public void ReplaceRange_NoSelection_SingleSegment_KeepsOrTakesFunction()
    {
        var doc = WithFunctions("ab", DONE);

        doc.ReplaceRange(0, 1, 0, 1, ["x"], [NONE]);
        Assert.Equal("axb", doc.GetFullText());
        Assert.Equal([DONE], doc.Functions);

        var caret = doc.ReplaceRange(0, 0, 0, 0, ["y"], [TODO]);
        Assert.Equal("yaxb", doc.GetFullText());
        Assert.Equal([TODO], doc.Functions);
        Assert.Equal((0L, 1), caret);
    }

    [Fact]
    public void ReplaceRange_SeveralSegments_FunctionsPerD7AndPayload()
    {
        // Text before the range: the first line keeps its function; the payload's own functions win elsewhere.
        var doc = WithFunctions("head tail", DONE);
        var caret = doc.ReplaceRange(0, 5, 0, 5, ["one", "two", "three "], [NONE, TODO, NONE]);
        Assert.Equal("head one\ntwo\nthree tail", doc.GetFullText());
        Assert.Equal([DONE, TODO, NONE], doc.Functions);
        Assert.Equal((2L, 6), caret);

        // At column 0 of a non-empty line: the line's function follows its text to the last line.
        var start = WithFunctions("tail", DONE);
        start.ReplaceRange(0, 0, 0, 0, ["one", ""], [TODO, NONE]);
        Assert.Equal("one\ntail", start.GetFullText());
        Assert.Equal([TODO, DONE], start.Functions);
    }

    [Fact]
    public void ReplaceRange_OverMultiLineSelection_IsOneUndoStep()
    {
        var doc = WithFunctions("a\nb\nc", TODO, DONE, NONE);

        doc.ReplaceRange(0, 0, 2, 1, ["x", "y"], [LineFunction.InReview, NONE]);

        Assert.Equal("x\ny", doc.GetFullText());
        Assert.Equal([LineFunction.InReview, NONE], doc.Functions);

        doc.Undo();
        Assert.Equal("a\nb\nc", doc.GetFullText());
        Assert.Equal([TODO, DONE, NONE], doc.Functions);
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public void ReplaceRange_CountMismatch_Throws()
    {
        var doc = new InMemoryDocument("a");

        Assert.Throws<ArgumentException>(() => doc.ReplaceRange(0, 0, 0, 0, ["x", "y"], [TODO]));
        Assert.Throws<ArgumentException>(() => doc.ReplaceRange(0, 0, 0, 0, [], []));
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public void DeletingEveryLine_ThenUndo_AddsNoBlankLine()
    {
        var doc = new InMemoryDocument("a\nb");

        doc.ReplaceLines(0, doc.LineCount, []);
        Assert.Equal(string.Empty, doc.GetFullText());

        doc.Undo();
        Assert.Equal("a\nb", doc.GetFullText());

        doc.Redo();
        doc.Undo();
        Assert.Equal("a\nb", doc.GetFullText());
    }

    [Fact]
    public void DeleteAcrossLines_DoesNotGiveTheJoinedLineADeletedLinesFont()
    {
        var doc = new InMemoryDocument("aaa\nbbb\nccc");
        doc.SetFormats(1, [new LineFormat(new FontSpec("Arial", null), null)]);

        doc.DeleteRange(0, 1, 2, 1);

        Assert.Equal("acc", doc.GetFullText());
        Assert.Null(doc.GetFormat(0));
        Assert.False(doc.HasFormats);
    }
}
