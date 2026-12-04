using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Keyboard edits through the real control off-screen: line edges, surrogate pairs, undo steps.</summary>
public sealed class HugeEditorEditingTests
{
    /// <summary>One emoji: a surrogate pair, two UTF-16 chars.</summary>
    private const string EMOJI = "\uD83D\uDE00";

    private const int LINE_COUNT = 100;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task CtrlBackspace_AtLineStart_JoinsWithThePreviousLineAsync() => RunEditorAsync(
        "ab\ncd",
        (window, editor, document) =>
        {
            editor.MoveCaretTo(1, 0);

            Press(window, PhysicalKey.Backspace, RawInputModifiers.Control);

            Assert.Equal("abcd", document.GetFullText());
            Assert.Equal((0L, 2), editor.CaretPosition);
        });

    [Fact]
    public Task CtrlDelete_AtLineEnd_JoinsWithTheNextLineAsync() => RunEditorAsync(
        "ab\ncd",
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 2);

            Press(window, PhysicalKey.Delete, RawInputModifiers.Control);

            Assert.Equal("abcd", document.GetFullText());
            Assert.Equal((0L, 2), editor.CaretPosition);
        });

    [Fact]
    public Task CtrlBackspace_AtDocumentStart_IsNotAnEditAsync() => RunEditorAsync(
        "ab",
        (window, editor, document) =>
        {
            var edits = 0;
            editor.Edited += (_, _) => edits++;
            editor.MoveCaretTo(0, 0);

            Press(window, PhysicalKey.Backspace, RawInputModifiers.Control);

            Assert.Equal(0, edits);
            Assert.False(document.CanUndo);
        });

    [Fact]
    public Task Backspace_AfterAnEmoji_RemovesItWholeAsync() => RunEditorAsync(
        "a" + EMOJI,
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 3);

            Press(window, PhysicalKey.Backspace, RawInputModifiers.None);

            Assert.Equal("a", document.GetFullText());
            Assert.Equal((0L, 1), editor.CaretPosition);
        });

    [Fact]
    public Task Delete_BeforeAnEmoji_RemovesItWholeAsync() => RunEditorAsync(
        "a" + EMOJI + "b",
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 1);

            Press(window, PhysicalKey.Delete, RawInputModifiers.None);

            Assert.Equal("ab", document.GetFullText());
        });

    [Fact]
    public Task LeftAndRight_StepOverAnEmojiWholeAsync() => RunEditorAsync(
        "a" + EMOJI + "b",
        (window, editor, _) =>
        {
            editor.MoveCaretTo(0, 1);

            Press(window, PhysicalKey.ArrowRight, RawInputModifiers.None);
            Assert.Equal((0L, 3), editor.CaretPosition);

            Press(window, PhysicalKey.ArrowLeft, RawInputModifiers.None);
            Assert.Equal((0L, 1), editor.CaretPosition);
        });

    [Fact]
    public Task Clicking_NeverPutsTheCaretInsideAnEmojiAsync() => RunEditorAsync(
        "a" + EMOJI + "b",
        (_, editor, _) =>
        {
            for (var x = 0; x < 200; x++)
            {
                Assert.NotEqual(2, editor.PositionFromPoint(new Point(x, 5)).Column);
            }
        });

    [Fact]
    public Task TypingOverASelection_IsOneUndoStepAsync() => RunEditorAsync(
        "abcd\nef",
        (window, editor, document) =>
        {
            editor.SetSelection(0, 1, 1, 1);

            window.KeyTextInput("X");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("aXf", document.GetFullText());

            editor.Undo();
            Assert.Equal("abcd\nef", document.GetFullText());
            Assert.False(document.CanUndo);
        });

    [Fact]
    public Task ReplaceRange_ShiftsTheFontsAfterItAsync() => RunEditorAsync(
        "cat and dog",
        (_, editor, document) =>
        {
            FontSpec font = new("Arial", null);
            document.SetFormats(0, [new LineFormat(default, [new FontRun(8, 11, font)])]);

            editor.ReplaceRange(0, 0, 3, "tiger");

            Assert.Equal("tiger and dog", document.GetLine(0));
            Assert.Equal([new FontRun(10, 13, font)], document.GetFormat(0)!.Runs);
        });

    [Fact]
    public Task Reload_ToShorterText_PullsTheCaretAndSelectionInAsync() => RunEditorAsync(
        "one\ntwo\nthree",
        (window, editor, document) =>
        {
            editor.SetSelection(1, 1, 2, 4);

            document.Reset("x");

            Assert.Equal((0L, 1), editor.CaretPosition);
            Assert.False(editor.HasSelection);
            Press(window, PhysicalKey.Backspace, RawInputModifiers.None);
            Assert.Equal(string.Empty, document.GetFullText());
        });

    [Fact]
    public Task ChangeMadeElsewhere_ThatShortensTheNote_PullsTheCaretInAsync() => RunEditorAsync(
        "one\ntwo\nthree",
        (window, editor, document) =>
        {
            editor.MoveCaretTo(2, 4);

            document.ReplaceLines(0, 3, ["ab"]);

            Assert.Equal((0L, 2), editor.CaretPosition);
            Press(window, PhysicalKey.Backspace, RawInputModifiers.None);
            Assert.Equal("a", document.GetFullText());
        });

    [Fact]
    public Task Undo_AwayFromTheEdit_LeavesNoFoldOnTheWrongLinesAsync() => RunEditorAsync(
        NumberedLines(),
        (window, editor, document) =>
        {
            editor.SetSelection(10, 0, 19, 2);
            editor.CollapseSelection();
            editor.MoveCaretTo(2, 0);
            Press(window, PhysicalKey.Enter, RawInputModifiers.None);
            editor.MoveCaretTo(50, 0);

            editor.Undo();

            Assert.Equal(LINE_COUNT, document.LineCount);
            Assert.False(editor.HasFolds);
            Assert.Equal(LINE_COUNT, editor.TotalLines);
        });

    [Fact]
    public Task LinesRemovedElsewhere_LeaveNoFoldOnTheWrongLinesAsync() => RunEditorAsync(
        NumberedLines(),
        (window, editor, document) =>
        {
            editor.SetSelection(10, 0, 19, 2);
            editor.CollapseSelection();

            document.ReplaceLines(0, 1, []);

            Assert.False(editor.HasFolds);
            Assert.Equal(LINE_COUNT - 1, editor.TotalLines);

            // A later edit of the editor's own still shifts a new fold as before.
            editor.SetSelection(10, 0, 19, 2);
            editor.CollapseSelection();
            editor.MoveCaretTo(2, 0);
            Press(window, PhysicalKey.Enter, RawInputModifiers.None);
            Assert.True(editor.HasFolds);
            Assert.Equal(LINE_COUNT - 9, editor.TotalLines);
        });

    private static string NumberedLines() => string.Join("\n", Enumerable.Range(0, LINE_COUNT).Select(i => "line " + i));

    private static Task RunEditorAsync(string text, Action<Window, HugeEditor, InMemoryDocument> body) =>
        _session.Value.Dispatch(
            () =>
            {
                HugeEditor editor = new();
                InMemoryDocument document = new(text);
                Window window = new() { Width = 600, Height = 300, Content = editor };
                window.Show();
                editor.SetDocument(document);
                editor.Focus();
                Dispatcher.UIThread.RunJobs();
                try
                {
                    body(window, editor, document);
                }
                finally
                {
                    window.Close();
                }

                return Task.FromResult(true);
            },
            CancellationToken.None);

    private static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }
}
