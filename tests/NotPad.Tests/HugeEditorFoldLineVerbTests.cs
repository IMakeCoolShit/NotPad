using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>A line command next to a collapsed region never leaves a fold hiding the wrong lines.</summary>
public sealed class HugeEditorFoldLineVerbTests
{
    private const int LINE_COUNT = 100;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task DeleteLineAboveFold_LeavesNoStaleFoldAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                var editor = new HugeEditor();
                editor.SetDocument(new InMemoryDocument(string.Join("\n", Enumerable.Range(0, LINE_COUNT).Select(i => "line " + i))));
                var window = new Window { Width = 600, Height = 400, Content = editor };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                try
                {
                    editor.SetSelection(10, 0, 19, 2);
                    editor.CollapseSelection();
                    editor.SetSelection(2, 0, 2, 0);
                    editor.DeleteSelectedLines();
                    Dispatcher.UIThread.RunJobs();

                    // A fold left on the old numbers would hide lines 11..19 of the shifted text, so display line 15 would be document line 24.
                    editor.ScrollToLine(15);
                    Assert.Equal(15, editor.FirstVisibleDocumentLine);
                    Assert.Equal(LINE_COUNT - 1, editor.TotalLines);
                }
                finally
                {
                    window.Close();
                }

                return Task.FromResult(true);
            },
            CancellationToken.None);
}
