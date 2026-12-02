using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>The editor's list Enter and typed checkboxes (plain text), through the real control off-screen.</summary>
public sealed class HugeEditorListTodoTests
{
    private const string TODO_LINE = "- [ ] buy milk";
    private const int TODO_MARK_COLUMN = 3;
    private const int SCAN_LIMIT = 800;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    private static readonly Point _farCorner = new(590, 290);

    private static (Window Window, HugeEditor Editor, InMemoryDocument Document) Show(string text)
    {
        HugeEditor editor = new();
        InMemoryDocument document = new(text);
        Window window = new() { Width = 600, Height = 300, Content = editor };
        window.Show();
        editor.SetDocument(document);
        Dispatcher.UIThread.RunJobs();
        return (window, editor, document);
    }

    /// <summary>A window point the editor maps to (line, column), found by asking the editor itself.</summary>
    private static Point PointFor(Window window, HugeEditor editor, long line, int column)
    {
        for (var y = 1; y < SCAN_LIMIT; y += 2)
        {
            for (var x = 1; x < SCAN_LIMIT; x++)
            {
                Point local = new(x, y);
                if (editor.PositionFromPoint(local) == (line, column))
                {
                    return editor.TranslatePoint(local, window) ?? local;
                }
            }
        }

        throw new InvalidOperationException($"No point maps to line {line}, column {column}.");
    }

    [Fact]
    public Task Enter_MidLine_IsAPlainBreakAsync() => RunEditorAsync(
        TODO_LINE,
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 10);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal(["- [ ] buy ", "milk"], LinesOf(document));
        });

    [Fact]
    public Task Enter_WithContinuationOff_IsAPlainBreakAsync() => RunEditorAsync(
        TODO_LINE,
        (window, editor, document) =>
        {
            editor.SetListContinuation(false);
            editor.MoveCaretTo(0, TODO_LINE.Length);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal([TODO_LINE, string.Empty], LinesOf(document));
        });

    [Fact]
    public Task Enter_PlainLine_IsUnchangedAsync() => RunEditorAsync(
        "  plain",
        (window, editor, document) =>
        {
            editor.MoveCaretTo(0, 7);

            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            Assert.Equal(["  plain", "  "], LinesOf(document));   // Enter keeps the indentation
            Assert.Equal((1L, 2), editor.CaretPosition);
        });

    [Fact]
    public Task TypedCheckbox_IsPlainText_ClickChangesNothingAsync() => RunEditorAsync(
        TODO_LINE,
        (window, editor, document) =>
        {
            editor.SetFunctionColumn(true);

            Click(window, PointFor(window, editor, 0, TODO_MARK_COLUMN), RawInputModifiers.None);

            Assert.Equal(TODO_LINE, document.GetLine(0));
            Assert.Equal(0, document.FunctionCount);
            Assert.False(document.CanUndo);

            editor.MoveCaretTo(0, TODO_LINE.Length);
            Press(window, PhysicalKey.Enter, RawInputModifiers.None);

            // A typed checkbox is a bullet line: Enter continues the bullet, and no function appears.
            Assert.Equal([TODO_LINE, "- "], LinesOf(document));
            Assert.Equal(0, document.FunctionCount);
        });

    [Fact]
    public Task ReplaceBeforeCaret_IsOneUndoStepAsync() => RunEditorAsync(
        "see [[Oth]] now",
        (_, editor, document) =>
        {
            editor.MoveCaretTo(0, 9);

            editor.ReplaceBeforeCaret(0, 4, 2, "[[Other]]");

            Assert.Equal("see [[Other]] now", document.GetLine(0));
            Assert.Equal((0L, 13), editor.CaretPosition);
            document.Undo();
            Assert.Equal("see [[Oth]] now", document.GetLine(0));
            Assert.False(document.CanUndo);

            editor.MoveCaretTo(0, 2);
            editor.ReplaceBeforeCaret(0, 4, 0, "ignored");
            Assert.Equal("see [[Oth]] now", document.GetLine(0));
        });

    [Fact]
    public Task TextTyped_IsRaisedForTypingButNotPasteAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                var (window, editor, _) = Show(string.Empty);
                try
                {
                    List<string> typed = [];
                    editor.TextTyped += (_, text) => typed.Add(text);
                    editor.Focus();
                    Dispatcher.UIThread.RunJobs();

                    window.KeyTextInput("[");
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(["["], typed);

                    await window.Clipboard!.SetTextAsync("[[pasted");
                    editor.Paste();
                    for (var i = 0; i < 20 && editor.CaretPosition.Column < 9; i++)
                    {
                        await Task.Delay(10);
                        Dispatcher.UIThread.RunJobs();
                    }

                    Assert.Equal((0L, 9), editor.CaretPosition);
                    Assert.Equal(["["], typed);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    private static Task RunEditorAsync(string text, Action<Window, HugeEditor, InMemoryDocument> body) =>
        _session.Value.Dispatch(
            () =>
            {
                var (window, editor, document) = Show(text);
                try
                {
                    editor.SetListContinuation(true);
                    editor.Focus();
                    Dispatcher.UIThread.RunJobs();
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

    private static List<string> LinesOf(InMemoryDocument document)
    {
        List<string> lines = [];
        for (long i = 0; i < document.LineCount; i++)
        {
            lines.Add(document.GetLine(i));
        }

        return lines;
    }

    private static void Click(Window window, Point point, RawInputModifiers modifiers)
    {
        window.MouseDown(point, MouseButton.Left, modifiers);
        window.MouseUp(point, MouseButton.Left, modifiers);
        Dispatcher.UIThread.RunJobs();
    }
}
