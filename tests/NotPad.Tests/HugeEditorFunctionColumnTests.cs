using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>The editor's function column, function verbs, Enter rules and Copy with Functions, through the real control off-screen.</summary>
public sealed class HugeEditorFunctionColumnTests
{
    private const int DEFAULT_FONT_SIZE = 13;
    private const int SCAN_LIMIT = 800;

    /// <summary>How far, per channel, a pixel must be from the column's background to count as glyph ink.</summary>
    private const int INK_THRESHOLD = 60;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;
    private static readonly DataFormat<string> _payloadFormat = DataFormat.CreateStringApplicationFormat(HugeEditor.LINE_FUNCTIONS_FORMAT_NAME);

    [Fact]
    public Task Gutter_ColumnShown_AddsItsWidthAsync() => RunAsync(
        "one\ntwo",
        null,
        (_, editor, _) =>
        {
            var shown = editor.GutterWidth;
            editor.SetFunctionColumn(false);
            var without = editor.GutterWidth;

            Assert.Equal(Math.Ceiling(DEFAULT_FONT_SIZE * 1.6), shown - without, 3);
            Assert.False(editor.IsFunctionColumnVisible);
            return Task.CompletedTask;
        });

    [Fact]
    public Task Gutter_ColumnHidden_KeepsFunctionsAndDrawsNoColumnAsync() => RunAsync(
        "one\ntwo",
        Encode(["one", "two"], LineFunction.ToDo, LineFunction.Done),
        (_, editor, document) =>
        {
            var shown = editor.GutterWidth;

            editor.ShowFunctionColumn = false;

            Assert.False(editor.IsFunctionColumnVisible);
            Assert.True(editor.GutterWidth < shown);
            Assert.Equal(editor.FunctionColumnLeft, editor.FunctionColumnRight);
            Assert.Equal(2, document.FunctionCount);

            editor.ShowFunctionColumn = true;
            Assert.Equal(shown, editor.GutterWidth);
            return Task.CompletedTask;
        });

    [Fact]
    public Task Gutter_LineNumbersOff_ColumnStillShownAsync() => RunAsync(
        "one",
        null,
        (_, editor, _) =>
        {
            editor.ShowLineNumbers = false;

            Assert.True(editor.IsFunctionColumnVisible);
            // Only the fold-arrow margin sits left of the column once the numbers are off.
            Assert.Equal(Math.Ceiling(DEFAULT_FONT_SIZE * 1.1), editor.FunctionColumnLeft, 3);
            Assert.Equal(Math.Ceiling(DEFAULT_FONT_SIZE * 1.1) + Math.Ceiling(DEFAULT_FONT_SIZE * 1.6), editor.GutterWidth, 3);
            return Task.CompletedTask;
        });

    [Fact]
    public Task Gutter_FontSizeChange_ResizesColumnAsync() => RunAsync(
        "one",
        null,
        (_, editor, _) =>
        {
            editor.FontSize = 20;

            Assert.Equal(Math.Ceiling(20 * 1.6), editor.FunctionColumnRight - editor.FunctionColumnLeft, 3);
            return Task.CompletedTask;
        });

    [Fact]
    public Task Gutter_HugeDocument_HasNoColumnAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "notpad-function-huge-" + Guid.NewGuid().ToString("N") + ".txt");
                await File.WriteAllTextAsync(path, "alpha\nbeta\n");
                try
                {
                    using var model = LargeFileModel.Open(path);
                    await model.BuildIndexAsync(null, CancellationToken.None);
                    HugeEditor editor = new();
                    Window window = new() { Width = 600, Height = 300, Content = editor };
                    window.Show();
                    try
                    {
                        editor.SetFunctionColumn(true);   // even if a host asked, a huge document has no column
                        editor.SetDocument(new HugeTextDocument(model));
                        Render(window);

                        Assert.False(editor.IsFunctionColumnVisible);
                        Assert.False(editor.SetLineFunctions(LineFunction.ToDo));
                        Assert.Empty(editor.FunctionTargetFunctions());
                    }
                    finally
                    {
                        window.Close();
                    }
                }
                finally
                {
                    File.Delete(path);
                }

                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task ColumnClick_RaisesMenuRequestForThatLine_CaretToColumnZeroAsync() => RunAsync(
        "one\ntwo\nthree",
        null,
        (window, editor, _) =>
        {
            List<FunctionMenuRequestEventArgs> requests = [];
            editor.FunctionMenuRequested += (_, e) => requests.Add(e);
            editor.MoveCaretTo(0, 2);

            Click(window, ColumnPoint(window, editor, 1));

            var request = Assert.Single(requests);
            Assert.Equal((1L, 1L), (request.StartLine, request.EndLine));
            Assert.Equal((1L, 0), editor.CaretPosition);
            Assert.False(editor.HasSelection);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ColumnClick_InsideSelection_TargetsAllSelectedLinesAsync() => RunAsync(
        "one\ntwo\nthree\nfour",
        null,
        (window, editor, _) =>
        {
            List<FunctionMenuRequestEventArgs> requests = [];
            editor.FunctionMenuRequested += (_, e) => requests.Add(e);
            editor.SetSelection(0, 1, 2, 2);

            Click(window, ColumnPoint(window, editor, 1));

            var request = Assert.Single(requests);
            Assert.Equal((0L, 2L), (request.StartLine, request.EndLine));
            Assert.Equal((0L, 1, 2L, 2), editor.Selection);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ColumnClick_BelowLastLine_DoesNothingAsync() => RunAsync(
        "one\ntwo",
        null,
        (window, editor, document) =>
        {
            List<FunctionMenuRequestEventArgs> requests = [];
            editor.FunctionMenuRequested += (_, e) => requests.Add(e);
            editor.MoveCaretTo(0, 2);
            var x = (editor.FunctionColumnLeft + editor.FunctionColumnRight) / 2;

            Click(window, editor.TranslatePoint(new Point(x, 250), window)!.Value);

            Assert.Empty(requests);
            Assert.Equal((0L, 2), editor.CaretPosition);
            Assert.False(document.CanUndo);
            return Task.CompletedTask;
        });

    [Fact]
    public Task PointerOverColumn_ShowsHandAndTooltipAsync() => RunAsync(
        "one\ntwo",
        Encode(["one", "two"], LineFunction.InReview, LineFunction.None),
        (window, editor, _) =>
        {
            window.MouseMove(ColumnPoint(window, editor, 0));
            Dispatcher.UIThread.RunJobs();
            Assert.StartsWith("In for review — click to mark done", editor.FunctionTip, StringComparison.Ordinal);
            Assert.Equal(editor.FunctionTip, ToolTip.GetTip(editor));
            Assert.NotNull(editor.Cursor);

            window.MouseMove(ColumnPoint(window, editor, 1));
            Dispatcher.UIThread.RunJobs();
            Assert.Null(editor.FunctionTip);

            window.MouseMove(ColumnPoint(window, editor, 0));
            window.MouseMove(editor.TranslatePoint(new Point(editor.GutterWidth + 40, 5), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(editor.FunctionTip);
            Assert.Null(ToolTip.GetTip(editor));
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public Task Render_EveryFunction_BothThemes_DrawsVisibleGlyphsAsync(string theme) => RunAsync(
        "todo\nprogress\nreview\ndone\ncomment\nnone",
        Encode(
            ["todo", "progress", "review", "done", "comment", "none"],
            LineFunction.ToDo, LineFunction.InProgress, LineFunction.InReview, LineFunction.Done, LineFunction.Comment, LineFunction.None),
        (window, editor, _) =>
        {
            window.RequestedThemeVariant = theme == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();

            using var frame = window.CaptureRenderedFrame();
            Assert.NotNull(frame);
            var rowHeight = RowHeight(editor);
            for (var line = 0; line < 5; line++)
            {
                Assert.True(InkInColumnRow(frame, window, editor, line, rowHeight) > 4, $"line {line} has no visible glyph in {theme}");
            }

            // A line with no function shows only the faint placeholder dot: far less ink than a glyph.
            Assert.True(InkInColumnRow(frame, window, editor, 5, rowHeight) < InkInColumnRow(frame, window, editor, 0, rowHeight));
            return Task.CompletedTask;
        });

    [Fact]
    public Task SetLineFunctions_Selection_SkipsBlankLines_OneUndoAsync() => RunAsync(
        "one\n\ntwo\nthree",
        null,
        (_, editor, document) =>
        {
            editor.SetSelection(0, 1, 2, 1);

            Assert.True(editor.SetLineFunctions(LineFunction.InProgress));

            Assert.Equal([LineFunction.InProgress, LineFunction.None, LineFunction.InProgress, LineFunction.None], Functions(document));
            Assert.Equal((0L, 1, 2L, 1), editor.Selection);
            Assert.Equal("one\n\ntwo\nthree", document.GetFullText());
            document.Undo();
            Assert.Equal(0, document.FunctionCount);
            Assert.False(document.CanUndo);
            return Task.CompletedTask;
        });

    [Fact]
    public Task SetLineFunctions_None_ClearsBlankLinesTooAsync() => RunAsync(
        "one\n\ntwo",
        Encode(["one", string.Empty, "two"], LineFunction.ToDo, LineFunction.Comment, LineFunction.Done),
        (_, editor, document) =>
        {
            editor.SetSelection(0, 0, 2, 3);

            Assert.True(editor.SetLineFunctions(LineFunction.None));
            Assert.Equal(0, document.FunctionCount);

            Assert.False(editor.SetLineFunctions(LineFunction.None));   // nothing changed: no step
            document.Undo();
            Assert.Equal(3, document.FunctionCount);
            return Task.CompletedTask;
        });

    [Fact]
    public Task SetLineFunctions_AllBlankRange_SetsThemAsync() => RunAsync(
        "\n\nafter",
        null,
        (_, editor, document) =>
        {
            editor.SetSelection(0, 0, 2, 0);   // ends at column 0 of "after", which is left out

            Assert.True(editor.SetLineFunctions(LineFunction.Comment));

            Assert.Equal([LineFunction.Comment, LineFunction.Comment, LineFunction.None], Functions(document));
            return Task.CompletedTask;
        });

    [Fact]
    public Task CycleLineFunctions_NoneToDoDoneNone_EachOneUndoAsync() => RunAsync(
        "buy milk",
        null,
        (_, editor, document) =>
        {
            Assert.True(editor.CycleLineFunctions());
            Assert.Equal(LineFunction.ToDo, document.GetFunction(0));
            Assert.True(editor.CycleLineFunctions());
            Assert.Equal(LineFunction.Done, document.GetFunction(0));
            Assert.True(editor.CycleLineFunctions());
            Assert.Equal(LineFunction.None, document.GetFunction(0));

            document.Undo();
            Assert.Equal(LineFunction.Done, document.GetFunction(0));
            document.Undo();
            Assert.Equal(LineFunction.ToDo, document.GetFunction(0));
            document.Undo();
            Assert.Equal(LineFunction.None, document.GetFunction(0));
            Assert.False(document.CanUndo);
            Assert.Equal("buy milk", document.GetFullText());
            return Task.CompletedTask;
        });

    [Fact]
    public Task CycleLineFunctions_Mixed_SetsToDoAsync() => RunAsync(
        "a\n\nb",
        Encode(["a", string.Empty, "b"], LineFunction.Done, LineFunction.None, LineFunction.Comment),
        (_, editor, document) =>
        {
            editor.SetSelection(0, 0, 2, 1);

            Assert.True(editor.CycleLineFunctions());
            Assert.Equal([LineFunction.ToDo, LineFunction.None, LineFunction.ToDo], Functions(document));

            // The blank line is skipped both when setting and when reading the cycle, so the next step is Done.
            Assert.True(editor.CycleLineFunctions());
            Assert.Equal([LineFunction.Done, LineFunction.None, LineFunction.Done], Functions(document));
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData((int)LineFunction.InProgress)]
    [InlineData((int)LineFunction.InReview)]
    public Task CycleLineFunctions_OpenState_GoesToDoneAsync(int function) => RunAsync(
        "working",
        Encode(["working"], (LineFunction)function),
        (_, editor, document) =>
        {
            Assert.True(editor.CycleLineFunctions());
            Assert.Equal(LineFunction.Done, document.GetFunction(0));
            return Task.CompletedTask;
        });

    [Fact]
    public Task CycleLineFunctions_ColumnDisabled_DoesNothingAsync() => RunAsync(
        "a",
        null,
        (_, editor, document) =>
        {
            editor.SetFunctionColumn(false);

            Assert.False(editor.CycleLineFunctions());
            Assert.Equal(0, document.FunctionCount);
            return Task.CompletedTask;
        });

    [Fact]
    public Task Enter_AtEndOfToDo_NewLineIsToDo_OneUndoAsync() => RunAsync(
        "buy milk\nafter",
        Encode(["buy milk", "after"], LineFunction.ToDo, LineFunction.None),
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 8);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal(["buy milk", string.Empty, "after"], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.ToDo, LineFunction.None], Functions(document));
            Assert.Equal((1L, 0), editor.CaretPosition);

            Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal(["buy milk", "after"], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.None], Functions(document));
            Assert.False(document.CanUndo);
            return Task.CompletedTask;
        });

    [Fact]
    public Task Enter_AtEndOfInProgress_ContinuesAsync() => RunAsync(
        "working",
        Encode(["working"], LineFunction.InProgress),
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 7);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal([LineFunction.InProgress, LineFunction.InProgress], Functions(document));
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData((int)LineFunction.Done)]
    [InlineData((int)LineFunction.Comment)]
    public Task Enter_AtEndOfDoneOrComment_NewLineNoneAsync(int function) => RunAsync(
        "line",
        Encode(["line"], (LineFunction)function),
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 4);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal(["line", string.Empty], Lines(document));
            Assert.Equal([(LineFunction)function, LineFunction.None], Functions(document));
            return Task.CompletedTask;
        });

    [Fact]
    public Task Enter_OnEmptyFunctionLine_ClearsFunction_NoNewLineAsync() => RunAsync(
        "a\n  ",
        Encode(["a", "  "], LineFunction.ToDo, LineFunction.ToDo),
        (window, editor, document) =>
        {
            editor.MoveCaretTo(1, 2);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal(["a", "  "], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.None], Functions(document));

            Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal([LineFunction.ToDo, LineFunction.ToDo], Functions(document));
            return Task.CompletedTask;
        });

    [Fact]
    public Task Enter_OnBulletToDo_ContinuesBulletAndFunctionAsync() => RunAsync(
        "  - milk",
        Encode(["  - milk"], LineFunction.ToDo),
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 8);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal(["  - milk", "  - "], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.ToDo], Functions(document));
            Assert.Equal((1L, 4), editor.CaretPosition);
            return Task.CompletedTask;
        });

    [Fact]
    public Task Enter_OnEmptyBulletToDo_EndsListAndClearsAsync() => RunAsync(
        "- milk\n- ",
        Encode(["- milk", "- "], LineFunction.ToDo, LineFunction.ToDo),
        (window, editor, document) =>
        {
            editor.MoveCaretTo(1, 2);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal(["- milk", string.Empty], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.None], Functions(document));

            Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal(["- milk", "- "], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.ToDo], Functions(document));
            return Task.CompletedTask;
        });

    [Fact]
    public Task Enter_ColumnHidden_IsAPlainBreak_FunctionsKeptAsync() => RunAsync(
        "buy milk\n",
        Encode(["buy milk", string.Empty], LineFunction.ToDo, LineFunction.ToDo),
        (window, editor, document) =>
        {
            editor.ShowFunctionColumn = false;

            // On the blank function line: a line break, not a silent clear.
            editor.MoveCaretTo(1, 0);
            Press(window, PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal(["buy milk", string.Empty, string.Empty], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.ToDo, LineFunction.None], Functions(document));

            // At the end of a To do line: the new line gets no function it could not show.
            editor.MoveCaretTo(0, 8);
            Press(window, PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal(["buy milk", string.Empty, string.Empty, string.Empty], Lines(document));
            Assert.Equal(LineFunction.ToDo, document.GetFunction(0));
            Assert.Equal(LineFunction.None, document.GetFunction(1));
            return Task.CompletedTask;
        });

    [Fact]
    public Task HiddenColumn_FunctionVerbAndUndo_RaiseTheNoticeAsync() => RunAsync(
        "buy milk",
        null,
        (window, editor, document) =>
        {
            var notices = 0;
            editor.HiddenFunctionsChanged += (_, _) => notices++;

            Assert.True(editor.CycleLineFunctions());
            Assert.Equal(0, notices);   // shown: the glyph is the feedback

            editor.ShowFunctionColumn = false;
            Assert.True(editor.CycleLineFunctions());
            Assert.Equal(1, notices);
            Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal(2, notices);
            Assert.Equal(LineFunction.ToDo, document.GetFunction(0));

            Press(window, PhysicalKey.A, RawInputModifiers.Control);
            window.KeyTextInput("x");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, notices);   // a text edit says nothing
            return Task.CompletedTask;
        });

    [Fact]
    public Task Undo_FunctionOnlyStep_KeepsFoldsAsync() => RunAsync(
        "head\nb\nc\nd\ntail",
        null,
        (window, editor, document) =>
        {
            editor.SetSelection(0, 0, 3, 1);
            editor.CollapseSelection();
            var collapsed = editor.TotalLines;
            Assert.True(collapsed < 5);

            editor.MoveCaretTo(4, 0);
            Assert.True(editor.SetLineFunctions(LineFunction.Done));
            Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            Assert.Equal(LineFunction.None, document.GetFunction(4));
            Press(window, PhysicalKey.Y, RawInputModifiers.Control);
            Assert.Equal(LineFunction.Done, document.GetFunction(4));

            Assert.Equal(collapsed, editor.TotalLines);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ColumnRightClick_MovesTheCaretToThatRowAsync() => RunAsync(
        "one\ntwo\nthree",
        null,
        (window, editor, _) =>
        {
            List<FunctionMenuRequestEventArgs> requests = [];
            editor.FunctionMenuRequested += (_, e) => requests.Add(e);
            editor.MoveCaretTo(0, 2);
            var point = ColumnPoint(window, editor, 2);

            window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal((2L, 0), editor.CaretPosition);
            Assert.Empty(requests);   // the context menu, not the function menu, opens on a right click
            return Task.CompletedTask;
        });

    [Fact]
    public Task ExternalChange_RefreshesTheGutterAtOnceAsync() => RunAsync(
        string.Join('\n', Enumerable.Range(1, 99).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture))),
        null,
        (_, editor, document) =>
        {
            var before = editor.GutterWidth;

            // As the Todos panel's Add box does: the document changes without the editor's own verbs.
            document.ReplaceLines(98, 1, ["99", "100"], [LineFunction.None, LineFunction.ToDo]);

            Assert.True(editor.GutterWidth > before);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ShiftEnter_NewLineHasNoFunctionAsync() => RunAsync(
        "buy milk",
        Encode(["buy milk"], LineFunction.ToDo),
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 8);

            Press(window, PhysicalKey.Enter, RawInputModifiers.Shift);

            Assert.Equal(["buy milk", string.Empty], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.None], Functions(document));
            return Task.CompletedTask;
        });

    [Fact]
    public Task Enter_MidLine_NewLineHasNoFunctionAsync() => RunAsync(
        "buy milk",
        Encode(["buy milk"], LineFunction.ToDo),
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 4);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal(["buy ", "milk"], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.None], Functions(document));
            return Task.CompletedTask;
        });

    [Fact]
    public Task Enter_AtColumnZero_FunctionMovesDownAsync() => RunAsync(
        "buy milk",
        Encode(["buy milk"], LineFunction.Done),
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 0);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal([string.Empty, "buy milk"], Lines(document));
            Assert.Equal([LineFunction.None, LineFunction.Done], Functions(document));
            return Task.CompletedTask;
        });

    [Fact]
    public Task Paste_SeveralLines_NewLinesHaveNoFunctionAsync() => RunAsync(
        "start end",
        Encode(["start end"], LineFunction.ToDo),
        async (window, editor, document) =>
        {
            await window.Clipboard!.SetTextAsync("x\n- [ ] y\nz");
            editor.MoveCaretTo(0, 6);

            editor.Paste();
            await SettleAsync(() => document.LineCount == 3);

            Assert.Equal(["start x", "- [ ] y", "zend"], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.None, LineFunction.None], Functions(document));
        });

    [Fact]
    public Task CutAndPaste_TodoStateCarriedAsync() => RunAsync(
        "keep\nmoved\nlast",
        Encode(["keep", "moved", "last"], LineFunction.None, LineFunction.InReview, LineFunction.None),
        async (window, editor, document) =>
        {
            editor.SetSelection(1, 0, 2, 0);
            editor.Cut();
            await SettleAsync(() => document.LineCount == 2);

            // D7 join: the cut line keeps no text, so its function goes with it; "last" keeps its own (none).
            Assert.Equal([LineFunction.None, LineFunction.None], Functions(document));
            Assert.Equal("[ ] moved\n", await window.Clipboard!.TryGetTextAsync());

            editor.MoveCaretTo(0, 0);
            editor.Paste();
            await SettleAsync(() => document.LineCount == 3);

            Assert.Equal(["moved", "keep", "last"], Lines(document));
            Assert.Equal([LineFunction.InReview, LineFunction.None, LineFunction.None], Functions(document));
        });

    [Fact]
    public Task Copy_TodoLines_CarryTickBoxes_OtherFunctionsTextOnlyAsync() => RunAsync(
        "buy milk\npaid rent\nnext\nplain",
        Encode(["buy milk", "paid rent", "next", "plain"], LineFunction.ToDo, LineFunction.Done, LineFunction.Comment, LineFunction.None),
        async (window, editor, _) =>
        {
            await window.Clipboard!.SetTextAsync("sentinel");
            editor.SetSelection(0, 0, 3, 5);

            editor.Copy();
            await SettleAsync(async () => await window.Clipboard!.TryGetTextAsync() != "sentinel");

            Assert.Equal("[ ] buy milk\n[x] paid rent\nnext\nplain", await window.Clipboard!.TryGetTextAsync());
            Assert.NotNull(await window.Clipboard!.TryGetValueAsync(_payloadFormat));
        });

    [Fact]
    public Task CopyThenPaste_TodoLines_PasteCleanWithTheirStatesAsync() => RunAsync(
        "buy milk\npaid rent\n",
        Encode(["buy milk", "paid rent", ""], LineFunction.ToDo, LineFunction.Done, LineFunction.None),
        async (window, editor, document) =>
        {
            await window.Clipboard!.SetTextAsync("sentinel");
            editor.SetSelection(0, 0, 1, 9);
            editor.Copy();
            await SettleAsync(async () => await window.Clipboard!.TryGetTextAsync() != "sentinel");

            editor.MoveCaretTo(2, 0);
            editor.Paste();
            await SettleAsync(() => document.LineCount == 4);

            Assert.Equal(["buy milk", "paid rent", "buy milk", "paid rent"], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.Done, LineFunction.ToDo, LineFunction.Done], Functions(document));
        });

    [Fact]
    public Task Copy_NoFunctions_IsPlainTextAsync() => RunAsync(
        "buy milk\nnext",
        null,
        async (window, editor, _) =>
        {
            await window.Clipboard!.SetTextAsync("sentinel");
            editor.SetSelection(0, 0, 1, 4);

            editor.Copy();
            await SettleAsync(async () => await window.Clipboard!.TryGetTextAsync() != "sentinel");

            Assert.Equal("buy milk\nnext", await window.Clipboard!.TryGetTextAsync());
            Assert.Null(await window.Clipboard!.TryGetValueAsync(_payloadFormat));
        });

    [Fact]
    public Task ColumnClick_OnTodo_TicksItDone_AgainUnticks_OneUndoEachAsync() => RunAsync(
        "buy milk\nnext",
        Encode(["buy milk", "next"], LineFunction.ToDo, LineFunction.None),
        (window, editor, document) =>
        {
            List<FunctionMenuRequestEventArgs> requests = [];
            editor.FunctionMenuRequested += (_, e) => requests.Add(e);

            Click(window, ColumnPoint(window, editor, 0));
            Assert.Equal(LineFunction.Done, document.GetFunction(0));
            Assert.Empty(requests);

            Click(window, editor.TranslatePoint(new Point(editor.GutterWidth + 40, 250), window)!.Value);
            Click(window, ColumnPoint(window, editor, 0));
            Assert.Equal(LineFunction.ToDo, document.GetFunction(0));

            document.Undo();
            Assert.Equal(LineFunction.Done, document.GetFunction(0));
            Assert.Equal(["buy milk", "next"], Lines(document));
            return Task.CompletedTask;
        });

    [Fact]
    public Task ColumnClick_OnInProgress_TicksDone_OnCommentOpensMenuAsync() => RunAsync(
        "a\nb",
        Encode(["a", "b"], LineFunction.InProgress, LineFunction.Comment),
        (window, editor, document) =>
        {
            List<FunctionMenuRequestEventArgs> requests = [];
            editor.FunctionMenuRequested += (_, e) => requests.Add(e);

            Click(window, ColumnPoint(window, editor, 0));
            Click(window, editor.TranslatePoint(new Point(editor.GutterWidth + 40, 250), window)!.Value);
            Click(window, ColumnPoint(window, editor, 1));

            Assert.Equal(LineFunction.Done, document.GetFunction(0));
            Assert.Equal(LineFunction.Comment, document.GetFunction(1));
            var request = Assert.Single(requests);
            Assert.Equal((1L, 1L), (request.StartLine, request.EndLine));
            return Task.CompletedTask;
        });

    [Fact]
    public Task ConvertTypedCheckboxes_OneUndo_ReturnsCountAsync() => RunAsync(
        "intro\n- [ ] a\nplain\n  * [x] b",
        Encode(["intro", "- [ ] a", "plain", "  * [x] b"], LineFunction.None, LineFunction.None, LineFunction.Comment, LineFunction.None),
        (_, editor, document) =>
        {
            Assert.Equal(2, editor.ConvertTypedCheckboxes());

            Assert.Equal(["intro", "a", "plain", "  b"], Lines(document));
            Assert.Equal([LineFunction.None, LineFunction.ToDo, LineFunction.Comment, LineFunction.Done], Functions(document));

            document.Undo();
            Assert.Equal(["intro", "- [ ] a", "plain", "  * [x] b"], Lines(document));
            Assert.Equal([LineFunction.None, LineFunction.None, LineFunction.Comment, LineFunction.None], Functions(document));
            Assert.False(document.CanUndo);
            return Task.CompletedTask;
        });

    [Fact]
    public Task ConvertTypedCheckboxes_None_NoUndoStepAsync() => RunAsync(
        "nothing [ ] here",
        null,
        (_, editor, document) =>
        {
            Assert.Equal(0, editor.ConvertTypedCheckboxes());
            Assert.False(document.CanUndo);
            return Task.CompletedTask;
        });

    [Fact]
    public Task MoveLines_FunctionFollowsAsync() => RunAsync(
        "a\nb\nc",
        Encode(["a", "b", "c"], LineFunction.ToDo, LineFunction.None, LineFunction.Done),
        (_, editor, document) =>
        {
            editor.MoveCaretTo(0, 0);

            editor.MoveSelectedLines(up: false);

            Assert.Equal(["b", "a", "c"], Lines(document));
            Assert.Equal([LineFunction.None, LineFunction.ToDo, LineFunction.Done], Functions(document));
            return Task.CompletedTask;
        });

    [Fact]
    public Task CopyWithFunctions_PutsPrefixedTextAndPayloadAsync() => RunAsync(
        "head buy milk\nreview it\nplain\ntail",
        Encode(["head buy milk", "review it", "plain", "tail"], LineFunction.ToDo, LineFunction.InReview, LineFunction.None, LineFunction.Done),
        async (window, editor, _) =>
        {
            await window.Clipboard!.SetTextAsync("sentinel");
            editor.SetSelection(0, 5, 3, 0);   // the last line only up to its start: its break, not its function

            editor.CopyWithFunctions();
            await SettleAsync(async () => await window.Clipboard!.TryGetTextAsync() != "sentinel");

            Assert.Equal("- [ ] buy milk\n[In for review] review it\nplain\n", await window.Clipboard!.TryGetTextAsync());
            var payload = await window.Clipboard!.TryGetValueAsync(_payloadFormat);
            Assert.True(LineFunctionClipboard.TryParse(payload, out var fragments, out var functions));
            Assert.Equal(["buy milk", "review it", "plain", string.Empty], fragments);
            Assert.Equal([LineFunction.ToDo, LineFunction.InReview, LineFunction.None, LineFunction.None], functions);
        });

    [Fact]
    public Task CopyWithFunctions_FromLineEnd_FirstLineGivesNoFunctionAsync() => RunAsync(
        "buy milk\nnext",
        Encode(["buy milk", "next"], LineFunction.ToDo, LineFunction.None),
        async (window, editor, _) =>
        {
            await window.Clipboard!.SetTextAsync("sentinel");
            editor.SetSelection(0, 8, 1, 4);

            editor.CopyWithFunctions();
            await SettleAsync(async () => await window.Clipboard!.TryGetTextAsync() != "sentinel");

            Assert.Equal("\nnext", await window.Clipboard!.TryGetTextAsync());
            Assert.True(LineFunctionClipboard.TryParse(await window.Clipboard!.TryGetValueAsync(_payloadFormat), out var fragments, out var functions));
            Assert.Equal([string.Empty, "next"], fragments);
            Assert.Equal([LineFunction.None, LineFunction.None], functions);
        });

    [Fact]
    public Task CopyFromLineEnd_PastedMidLine_HostKeepsItsFunctionAsync() => RunAsync(
        "buy milk\nnext\nremember this",
        Encode(["buy milk", "next", "remember this"], LineFunction.ToDo, LineFunction.None, LineFunction.Comment),
        async (window, editor, document) =>
        {
            editor.SetSelection(0, 8, 1, 4);
            editor.CopyWithFunctions();
            await SettleAsync(async () => await window.Clipboard!.TryGetValueAsync(_payloadFormat) != null);
            editor.MoveCaretTo(2, 8);

            editor.Paste();
            await SettleAsync(() => document.LineCount == 4);

            Assert.Equal(["buy milk", "next", "remember", "next this"], Lines(document));
            Assert.Equal(LineFunction.Comment, document.GetFunction(2));
        });

    [Fact]
    public Task PasteWithFunctions_OneFragmentMidLine_KeepsTheHostFunctionAsync() => RunAsync(
        "note: here",
        Encode(["note: here"], LineFunction.Comment),
        async (window, editor, document) =>
        {
            await PutPayloadAsync(window, ["milk"], [LineFunction.ToDo]);
            editor.MoveCaretTo(0, 6);

            editor.Paste();
            await SettleAsync(() => document.GetLine(0).Length > 10);

            Assert.Equal(["note: milkhere"], Lines(document));
            Assert.Equal([LineFunction.Comment], Functions(document));
        });

    [Fact]
    public Task PasteWithFunctions_OneFragmentIntoLineWithoutFunction_TakesItsFunctionAsync() => RunAsync(
        "plain ",
        null,
        async (window, editor, document) =>
        {
            await PutPayloadAsync(window, ["milk"], [LineFunction.ToDo]);
            editor.MoveCaretTo(0, 6);

            editor.Paste();
            await SettleAsync(() => document.GetLine(0).Length > 6);

            Assert.Equal(["plain milk"], Lines(document));
            Assert.Equal([LineFunction.ToDo], Functions(document));
        });

    [Fact]
    public Task CopyWithFunctions_NoSelection_LeavesClipboardAsync() => RunAsync(
        "buy milk",
        Encode(["buy milk"], LineFunction.ToDo),
        async (window, editor, _) =>
        {
            await window.Clipboard!.SetTextAsync("sentinel");

            editor.CopyWithFunctions();
            await PumpAsync();

            Assert.Equal("sentinel", await window.Clipboard!.TryGetTextAsync());
        });

    [Fact]
    public Task PasteWithFunctions_RestoresFunctionsAndCleanText_OneUndoAsync() => RunAsync(
        "x",
        null,
        async (window, editor, document) =>
        {
            await PutPayloadAsync(window, ["buy milk", "call bank"], [LineFunction.ToDo, LineFunction.Done]);
            editor.MoveCaretTo(0, 1);

            editor.Paste();
            await SettleAsync(() => document.LineCount == 2);

            Assert.Equal(["xbuy milk", "call bank"], Lines(document));
            Assert.Equal([LineFunction.ToDo, LineFunction.Done], Functions(document));
            Assert.Equal((1L, 9), editor.CaretPosition);

            document.Undo();
            Assert.Equal(["x"], Lines(document));
            Assert.Equal(0, document.FunctionCount);
            Assert.False(document.CanUndo);
        });

    [Fact]
    public Task PasteWithFunctions_OverSelection_OneUndoAsync() => RunAsync(
        "one\ntwo\nthree",
        Encode(["one", "two", "three"], LineFunction.None, LineFunction.Comment, LineFunction.None),
        async (window, editor, document) =>
        {
            await PutPayloadAsync(window, ["a", "b"], [LineFunction.InProgress, LineFunction.None]);
            editor.SetSelection(0, 0, 2, 5);

            editor.Paste();
            await SettleAsync(() => document.LineCount == 2);

            Assert.Equal(["a", "b"], Lines(document));
            Assert.Equal([LineFunction.InProgress, LineFunction.None], Functions(document));

            document.Undo();
            Assert.Equal(["one", "two", "three"], Lines(document));
            Assert.Equal([LineFunction.None, LineFunction.Comment, LineFunction.None], Functions(document));
            Assert.False(document.CanUndo);
        });

    [Fact]
    public Task PasteWithFunctions_IntoATabWithoutFunctions_InsertsCleanTextAsync() => RunAsync(
        "x",
        null,
        async (window, editor, document) =>
        {
            editor.SetFunctionColumn(false);   // as for a streamed or huge tab
            await PutPayloadAsync(window, ["buy milk", "call bank"], [LineFunction.ToDo, LineFunction.Done]);
            editor.MoveCaretTo(0, 1);

            editor.Paste();
            await SettleAsync(() => document.LineCount == 2);

            Assert.Equal(["xbuy milk", "call bank"], Lines(document));
            Assert.Equal(0, document.FunctionCount);
        });

    [Fact]
    public Task PasteWithFunctions_IntoHugeDocument_InsertsCleanTextAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                var path = Path.Combine(Path.GetTempPath(), "notpad-function-paste-huge-" + Guid.NewGuid().ToString("N") + ".txt");
                await File.WriteAllTextAsync(path, "alpha\nbeta\n");
                try
                {
                    using var model = LargeFileModel.Open(path);
                    await model.BuildIndexAsync(null, CancellationToken.None);
                    HugeTextDocument document = new(model);
                    HugeEditor editor = new();
                    Window window = new() { Width = 600, Height = 300, Content = editor };
                    window.Show();
                    try
                    {
                        editor.SetDocument(document);
                        Render(window);
                        await PutPayloadAsync(window, ["buy milk", "call bank"], [LineFunction.ToDo, LineFunction.Done]);
                        editor.MoveCaretTo(0, 0);

                        editor.Paste();
                        await SettleAsync(() => document.GetLine(0) != "alpha");

                        Assert.Equal("buy milk", document.GetLine(0));
                        Assert.Equal("call bankalpha", document.GetLine(1));
                    }
                    finally
                    {
                        window.Close();
                    }
                }
                finally
                {
                    File.Delete(path);
                }

                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task Paste_ForgedPayload_FallsBackToTextAsync() => RunAsync(
        "x",
        null,
        async (window, editor, document) =>
        {
            // The hash is for other text: the payload is refused and the ordinary text item is pasted.
            var forged = LineFunctionClipboard.ToPayload(["real"], [LineFunction.ToDo]).Replace("real", "fake", StringComparison.Ordinal);
            DataTransfer transfer = new();
            transfer.Add(DataTransferItem.CreateText("- [ ] fake"));
            transfer.Add(DataTransferItem.Create(_payloadFormat, forged));
            await window.Clipboard!.SetDataAsync(transfer);
            editor.MoveCaretTo(0, 1);

            editor.Paste();
            await SettleAsync(() => document.GetLine(0).Length > 1);

            Assert.Equal(["x- [ ] fake"], Lines(document));
            Assert.Equal(0, document.FunctionCount);
        });

    private static async Task PutPayloadAsync(Window window, string[] fragments, LineFunction[] functions)
    {
        DataTransfer transfer = new();
        transfer.Add(DataTransferItem.CreateText(LineFunctionClipboard.ToReadableText(fragments, functions)));
        transfer.Add(DataTransferItem.Create(_payloadFormat, LineFunctionClipboard.ToPayload(fragments, functions)));
        await window.Clipboard!.SetDataAsync(transfer);
    }

    private static string? Encode(string[] lines, params LineFunction[] functions) => LineFunctionCodec.Encode(lines, functions);

    [Fact]
    public Task Render_ScrolledSideways_TextNeverPaintsOverTheGutterAsync() => RunAsync(
        "short\n" + new string('W', 400),
        Encode(["short", new string('W', 400)], LineFunction.ToDo, LineFunction.None),
        (window, editor, _) =>
        {
            var gutterBefore = GutterPixels(window, editor);

            // The caret at the far end of the long line scrolls the text a long way left, past the gutter.
            editor.MoveCaretTo(1, 400);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(gutterBefore, GutterPixels(window, editor));
            return Task.CompletedTask;
        });

    /// <summary>The gutter's pixels, below the first row so the caret's band and line never reach them.</summary>
    private static byte[] GutterPixels(Window window, HugeEditor editor)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var origin = editor.TranslatePoint(new Point(0, 0), window)!.Value;
        var right = (int)Math.Floor(origin.X + editor.GutterWidth);
        var rowHeight = RowHeight(editor);
        using var buffer = frame.Lock();
        var pixels = new byte[buffer.RowBytes * buffer.Size.Height];
        Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);

        var top = (int)origin.Y + rowHeight;
        var gutter = new List<byte>();
        for (var y = top; y < top + rowHeight; y++)
        {
            gutter.AddRange(pixels.AsSpan((y * buffer.RowBytes) + ((int)origin.X * 4), (right - (int)origin.X) * 4).ToArray());
        }

        return [.. gutter];
    }

    private static Task RunAsync(string text, string? functions, Func<Window, HugeEditor, InMemoryDocument, Task> body) =>
        _session.Value.Dispatch(
            async () =>
            {
                HugeEditor editor = new();
                InMemoryDocument document = new(text, functions);
                Window window = new() { Width = 600, Height = 300, Content = editor };
                window.Show();
                try
                {
                    editor.SetFunctionColumn(true);
                    editor.SetListContinuation(true);
                    editor.SetDocument(document);
                    editor.Focus();
                    Dispatcher.UIThread.RunJobs();
                    await body(window, editor, document);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    /// <summary>A window point in the function column on <paramref name="line"/>'s row.</summary>
    private static Point ColumnPoint(Window window, HugeEditor editor, long line)
    {
        var x = (editor.FunctionColumnLeft + editor.FunctionColumnRight) / 2;
        for (var y = 1; y < SCAN_LIMIT; y++)
        {
            if (editor.PositionFromPoint(new Point(editor.GutterWidth + 20, y)).Line == line)
            {
                return editor.TranslatePoint(new Point(x, y + 2), window)!.Value;
            }
        }

        throw new InvalidOperationException($"No row shows line {line}.");
    }

    /// <summary>The row height, measured as the first y that maps to line 1.</summary>
    private static int RowHeight(HugeEditor editor)
    {
        for (var y = 1; y < SCAN_LIMIT; y++)
        {
            if (editor.PositionFromPoint(new Point(editor.GutterWidth + 20, y)).Line == 1)
            {
                return y;
            }
        }

        throw new InvalidOperationException("The document has a single line.");
    }

    /// <summary>Pixels in one row of the column that stand out from the column's background (its top-left pixel).</summary>
    private static int InkInColumnRow(WriteableBitmap frame, Window window, HugeEditor editor, int line, int rowHeight)
    {
        var origin = editor.TranslatePoint(new Point(editor.FunctionColumnLeft, 0), window)!.Value;
        var left = (int)Math.Ceiling(origin.X) + 1;
        var right = (int)Math.Floor(origin.X + editor.FunctionColumnRight - editor.FunctionColumnLeft) - 1;
        var top = (int)origin.Y + line * rowHeight;
        using var buffer = frame.Lock();
        var pixels = new byte[buffer.RowBytes * buffer.Size.Height];
        Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);

        int Pixel(int x, int y) => y * buffer.RowBytes + x * 4;
        var background = Pixel(left, top + 1);
        var ink = 0;
        for (var y = top + 1; y < top + rowHeight - 1; y++)
        {
            for (var x = left; x < right; x++)
            {
                var at = Pixel(x, y);
                var distance = Math.Abs(pixels[at] - pixels[background])
                    + Math.Abs(pixels[at + 1] - pixels[background + 1])
                    + Math.Abs(pixels[at + 2] - pixels[background + 2]);
                if (distance > INK_THRESHOLD)
                {
                    ink++;
                }
            }
        }

        return ink;
    }

    private static void Render(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        using var frame = window.CaptureRenderedFrame();
    }

    private static void Click(Window window, Point point)
    {
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PumpAsync()
    {
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(10);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static Task SettleAsync(Func<bool> condition) => SettleAsync(() => Task.FromResult(condition()));

    private static async Task SettleAsync(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (await condition())
            {
                return;
            }

            await Task.Delay(10);
        }

        Assert.Fail("The condition was not met in time.");
    }

    private static List<string> Lines(InMemoryDocument document) => [.. document.Lines];

    private static List<LineFunction> Functions(InMemoryDocument document) => [.. document.Functions];
}
