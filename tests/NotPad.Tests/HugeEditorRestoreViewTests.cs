using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>The editor puts back a caret and a scroll position exactly, as Back needs, and reports the top line in document terms.</summary>
public sealed class HugeEditorRestoreViewTests
{
    private const int LINE_COUNT = 500;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task RestoreView_SetsCaretAndFirstDocumentLineAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                var (window, editor) = Show();
                try
                {
                    editor.RestoreView(250, 3, 240);
                    Dispatcher.UIThread.RunJobs();

                    Assert.Equal((250L, 3), editor.CaretPosition);
                    Assert.False(editor.HasSelection);
                    Assert.Equal(240, editor.FirstVisibleDocumentLine);
                }
                finally
                {
                    window.Close();
                }

                return Task.FromResult(true);
            },
            CancellationToken.None);

    [Fact]
    public Task RestoreView_PastEnd_ClampsAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                var (window, editor) = Show();
                try
                {
                    editor.RestoreView(LINE_COUNT + 10, 99, LINE_COUNT + 10);
                    Dispatcher.UIThread.RunJobs();

                    Assert.Equal((LINE_COUNT - 1L, ("line " + (LINE_COUNT - 1)).Length), editor.CaretPosition);
                    Assert.Equal(LINE_COUNT - 1, editor.FirstVisibleDocumentLine);
                }
                finally
                {
                    window.Close();
                }

                return Task.FromResult(true);
            },
            CancellationToken.None);

    [Fact]
    public Task RestoreView_BeforeFirstLayout_IsNotUndoneByThePendingRevealAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                var editor = new HugeEditor();
                editor.SetDocument(new InMemoryDocument(Text()));
                editor.MoveCaretTo(LINE_COUNT - 1, 0);   // leaves a reveal pending for the first render
                editor.RestoreView(100, 0, 90);

                var window = new Window { Width = 600, Height = 400, Content = editor };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();

                    Assert.Equal(90, editor.FirstVisibleDocumentLine);
                    Assert.Equal((100L, 0), editor.CaretPosition);
                }
                finally
                {
                    window.Close();
                }

                return Task.FromResult(true);
            },
            CancellationToken.None);

    [Fact]
    public Task FirstVisibleDocumentLine_WithFold_MapsToDocumentLineAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                var (window, editor) = Show();
                try
                {
                    // Fold lines 10..19 away: display line 15 is document line 24 below the fold.
                    editor.SetSelection(10, 0, 19, 2);
                    editor.CollapseSelection();
                    Dispatcher.UIThread.RunJobs();

                    editor.ScrollToLine(15);

                    Assert.Equal(15, editor.FirstVisibleLine);
                    Assert.Equal(24, editor.FirstVisibleDocumentLine);
                }
                finally
                {
                    window.Close();
                }

                return Task.FromResult(true);
            },
            CancellationToken.None);

    private static (Window Window, HugeEditor Editor) Show()
    {
        var editor = new HugeEditor();
        editor.SetDocument(new InMemoryDocument(Text()));
        var window = new Window { Width = 600, Height = 400, Content = editor };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, editor);
    }

    private static string Text() => string.Join("\n", Enumerable.Range(0, LINE_COUNT).Select(i => "line " + i));
}
