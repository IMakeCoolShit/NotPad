using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>Keyboard edits through the real control off-screen: line edges, surrogate pairs, undo steps.</summary>
public sealed class HugeEditorEditingTests
{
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
