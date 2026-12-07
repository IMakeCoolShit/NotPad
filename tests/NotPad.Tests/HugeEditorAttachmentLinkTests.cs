using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Clicking an attachment link in the editor, through the real control off-screen: only a click that presses and
/// releases on the link's own text opens it.
/// </summary>
public sealed class HugeEditorAttachmentLinkTests
{
    private const string ATTACHMENT_NAME = "shot.png";
    private const string TEXT = "see [" + ATTACHMENT_NAME + "]";
    private const int LINK_COLUMN = 7;   // inside "[shot.png]", which starts at column 4
    private const int SCAN_LIMIT = 600;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task Click_OnTheLinkText_OpensItOnReleaseAsync() => RunAsync((window, editor, opened) =>
    {
        var link = LinkPoint(window, editor);

        window.MouseDown(link, MouseButton.Left, RawInputModifiers.None);
        Assert.Empty(opened);   // never on press

        window.MouseUp(link, MouseButton.Left, RawInputModifiers.None);
        Assert.Equal([ATTACHMENT_NAME], opened);
    });

    [Fact]
    public Task Click_InTheEmptySpaceBelowTheLink_DoesNotOpenItAsync() => RunAsync((window, editor, opened) =>
    {
        var link = LinkPoint(window, editor);
        var below = new Point(link.X, link.Y + 120);

        window.MouseDown(below, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(below, MouseButton.Left, RawInputModifiers.None);

        Assert.Empty(opened);
    });

    [Fact]
    public Task Click_PastTheEndOfTheLinksLine_DoesNotOpenItAsync() => RunAsync((window, editor, opened) =>
    {
        var link = LinkPoint(window, editor);
        var pastEnd = new Point(window.Width - 20, link.Y);

        window.MouseDown(pastEnd, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(pastEnd, MouseButton.Left, RawInputModifiers.None);

        Assert.Empty(opened);
    });

    [Fact]
    public Task Press_OnTheLink_ReleasedElsewhere_SelectsWithoutOpeningAsync() => RunAsync((window, editor, opened) =>
    {
        var link = LinkPoint(window, editor);
        var start = editor.TranslatePoint(new Point(editor.GutterWidth + 2, link.Y), window)!.Value;

        window.MouseDown(link, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(start, RawInputModifiers.LeftMouseButton);
        window.MouseUp(start, MouseButton.Left, RawInputModifiers.None);

        Assert.Empty(opened);
    });

    [Fact]
    public Task ShiftClick_OnTheLink_ExtendsTheSelectionWithoutOpeningAsync() => RunAsync((window, editor, opened) =>
    {
        var link = LinkPoint(window, editor);

        window.MouseDown(link, MouseButton.Left, RawInputModifiers.Shift);
        window.MouseUp(link, MouseButton.Left, RawInputModifiers.Shift);

        Assert.Empty(opened);
    });

    private static Task RunAsync(Action<Window, HugeEditor, List<string>> body) =>
        _session.Value.Dispatch(
            () =>
            {
                HugeEditor editor = new();
                Window window = new() { Width = 600, Height = 300, Content = editor };
                window.Show();
                try
                {
                    List<string> opened = [];
                    editor.SetAttachmentLinks(
                        inner => string.Equals(inner, ATTACHMENT_NAME, StringComparison.Ordinal),
                        (name, _) => opened.Add(name));
                    editor.SetDocument(new InMemoryDocument(TEXT, null));
                    editor.Focus();
                    Dispatcher.UIThread.RunJobs();
                    body(window, editor, opened);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    /// <summary>A window point over the link's text on the first row.</summary>
    private static Point LinkPoint(Window window, HugeEditor editor)
    {
        for (var x = (int)editor.GutterWidth; x < SCAN_LIMIT; x++)
        {
            if (editor.PositionFromPoint(new Point(x, 5)) == (0, LINK_COLUMN))
            {
                return editor.TranslatePoint(new Point(x, 5), window)!.Value;
            }
        }

        throw new InvalidOperationException("No point shows the link.");
    }
}
