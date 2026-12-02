using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Layout;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>A caret reveal that waited for the editor's first size is applied in the next render, without breaking it.</summary>
public sealed class HugeEditorCaretRevealTests
{
    private const int LINE_COUNT = 500;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    /// <remarks>
    /// The listener does what the note view's scroll bar does: it sets layout properties when the view changes. Raised
    /// from inside the render pass, that throws "Visual was invalidated during the render pass".
    /// </remarks>
    [Fact]
    public Task PendingReveal_RendersAndNotifiesAfterTheRenderPassAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                var editor = new HugeEditor();
                editor.SetDocument(new InMemoryDocument(string.Join("\n", Enumerable.Range(0, LINE_COUNT).Select(i => "line " + i))));
                var scroll = new ScrollBar { Orientation = Orientation.Vertical, Width = 14, Minimum = 0 };
                editor.ViewChanged += (_, _) =>
                {
                    scroll.Maximum = Math.Max(0, editor.TotalLines - 1);
                    scroll.ViewportSize = editor.ViewportLines;
                    scroll.Value = editor.FirstVisibleLine;
                };

                // No size yet: the reveal is left pending for the first render.
                editor.MoveCaretTo(LINE_COUNT - 1, 0);
                Assert.Equal(0, editor.FirstVisibleLine);

                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                Grid.SetColumn(scroll, 1);
                grid.Children.Add(editor);
                grid.Children.Add(scroll);
                var window = new Window { Width = 600, Height = 400, Content = grid };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    using (window.CaptureRenderedFrame())
                    {
                    }

                    Dispatcher.UIThread.RunJobs();

                    Assert.True(editor.FirstVisibleLine > 0, "the caret's line is scrolled into view");
                    Assert.Equal(editor.FirstVisibleLine, (long)scroll.Value);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);
}
