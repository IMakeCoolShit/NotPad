using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NotPad.Core.Models;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The find bar's Whole word / Regex options, driven through the real shell off-screen.</summary>
public sealed class FindBarHeadlessTests
{
    private const string INVALID_PREFIX = "Invalid pattern: ";
    private const string PATTERNS_OFF_TIP = "Regex and whole word are off for very large files: they are searched as a byte stream.";
    private const int NARROW_WIDTH = 800;

    [Fact]
    public Task InvalidRegex_ShowsMessageAndNoHighlightAsync() =>
        HeadlessShell.RunAsync((window, _, _) =>
        {
            var editor = window.EditorHost;
            editor.InsertTextAtCaret("abc def");
            editor.Invoke(EditorAction.Find);
            Dispatcher.UIThread.RunJobs();

            editor.RegexCheck.IsChecked = true;
            editor.FindBox.Text = "(abc";
            Dispatcher.UIThread.RunJobs();

            Assert.StartsWith(INVALID_PREFIX, editor.FindInfo.Text);
            Assert.Contains("findError", editor.FindInfo.Classes);
            Assert.Null(editor.Editor.SearchHighlight);

            // Fixing the pattern clears the error and highlights again.
            editor.FindBox.Text = "(abc)";
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("findError", editor.FindInfo.Classes);
            Assert.NotNull(editor.Editor.SearchHighlight);
            return Task.CompletedTask;
        });

    [Fact]
    public Task HugeTab_DisablesWholeWordAndRegexWithReasonAsync() =>
        HeadlessShell.RunAsync(async (_, _, services) =>
        {
            var path = Path.Combine(Path.GetTempPath(), "notpad-findbar-" + Guid.NewGuid().ToString("N") + ".txt");
            await File.WriteAllTextAsync(path, "alpha\nbeta\n", new UTF8Encoding(false));
            NoteEditorView view = new();
            Window host = new() { Width = 900, Height = 400, Content = view };
            using var huge = new LargeFileViewModel(path, services.Log);
            try
            {
                await huge.InitializeAsync();
                Note note = new() { Title = "huge", Content = string.Empty, LinkedFilePath = path };
                using var tab = NoteTabViewModel.CreateHugeFile(note, huge, services.Notes, services.NoteRows, services.Languages, services.Dialogs, services.Log);

                host.Show();
                view.RegexCheck.IsChecked = true;
                view.WholeWordCheck.IsChecked = true;
                view.DataContext = tab;
                view.Invoke(EditorAction.Find);
                Dispatcher.UIThread.RunJobs();

                Assert.False(view.RegexCheck.IsEnabled);
                Assert.False(view.WholeWordCheck.IsEnabled);
                Assert.False(view.RegexCheck.IsChecked == true);
                Assert.False(view.WholeWordCheck.IsChecked == true);
                Assert.Equal(PATTERNS_OFF_TIP, ToolTip.GetTip(view.RegexCheck));
                Assert.Equal(PATTERNS_OFF_TIP, ToolTip.GetTip(view.WholeWordCheck));
                view.DataContext = null;
            }
            finally
            {
                host.Close();
                File.Delete(path);
            }
        });

    [Fact]
    public Task ReplaceOne_RegexGroup_ReplacesSelectionOnlyAsync() =>
        HeadlessShell.RunAsync((window, viewModel, _) =>
        {
            var editor = window.EditorHost;
            editor.InsertTextAtCaret("john@example and jane@test");
            editor.Invoke(EditorAction.Replace);
            Dispatcher.UIThread.RunJobs();

            editor.RegexCheck.IsChecked = true;
            editor.FindBox.Text = @"(\w+)@(\w+)";
            editor.ReplaceBox.Text = "$2 at $1";
            Click(editor.FindNextButton);   // selects the first match (wraps from the end)
            Click(editor.ReplaceButton);    // replaces only that one, then selects the next

            var document = viewModel.SelectedTab!.EditorDocument;
            Assert.Equal("example at john and jane@test", document.GetLine(0));
            Assert.Equal((0L, 20, 0L, 29), editor.Editor.Selection);

            document.Undo();
            Assert.Equal("john@example and jane@test", document.GetLine(0));
            return Task.CompletedTask;
        });

    [Fact]
    public Task CtrlH_OpensReplaceAsync() =>
        HeadlessShell.RunAsync((window, _, _) =>
        {
            var editor = window.EditorHost;
            editor.Invoke(EditorAction.Focus);
            Dispatcher.UIThread.RunJobs();
            Assert.False(editor.FindBar.IsVisible);

            HeadlessShell.Press(window, PhysicalKey.H, RawInputModifiers.Control);

            Assert.True(editor.FindBar.IsVisible);
            Assert.True(editor.ReplaceBox.IsVisible);
            Assert.True(editor.ReplaceAllButton.IsVisible);
            return Task.CompletedTask;
        });

    [Fact]
    public Task FindBar_FitsAt800pxAsync() =>
        HeadlessShell.RunAsync((window, _, _) =>
        {
            window.Width = NARROW_WIDTH;
            var editor = window.EditorHost;
            editor.Invoke(EditorAction.Replace);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var close = editor.FindCloseButton;
            var corner = close.TranslatePoint(new Point(close.Bounds.Width, close.Bounds.Height), editor.FindBar);
            Assert.NotNull(corner);
            Assert.True(corner.Value.X <= editor.FindBar.Bounds.Width, $"close button ends at {corner.Value.X}, bar is {editor.FindBar.Bounds.Width}");
            Assert.True(close.IsEffectivelyVisible);
            return Task.CompletedTask;
        });

    [Fact]
    public async Task HugeTabFind_StillRunningAtTabSwitch_LeavesTheNewTabsSelectionAloneAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "notpad-findbar-switch-" + Guid.NewGuid().ToString("N") + ".log");
        await WriteLargeTextFileAsync(path, lastLine: "needle");
        try
        {
            await HeadlessShell.RunAsync(async (window, viewModel, _) =>
            {
                var note = viewModel.SelectedTab!;
                var editor = window.EditorHost;
                editor.InsertTextAtCaret("one\ntwo\nthree");
                editor.Editor.SetSelection(0, 0, 0, 0);

                await viewModel.OpenFileIntoSelectedTabAsync(path);
                await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { IsHugeFile: true, HugeFile.Document: not null });
                editor.Invoke(EditorAction.Find);
                Dispatcher.UIThread.RunJobs();
                editor.FindBox.Text = "needle";

                // The disk search is still scanning when the user switches back to the note.
                editor.FindNextButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                viewModel.SelectedTab = note;
                await HeadlessShell.SettleUntilAsync(() => ReferenceEquals(editor.DataContext, note));
                await HeadlessShell.PumpAsync(500);

                Assert.Equal((0L, 0, 0L, 0), editor.Editor.Selection);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task HugeReplaceAll_FindStartedMidway_StillReplacesEveryMatchAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "notpad-findbar-replace-" + Guid.NewGuid().ToString("N") + ".log");
        await WriteLargeTextFileAsync(path, lastLine: "needle");
        try
        {
            await RunHugeFindBarAsync(path, async (view, huge) =>
            {
                view.MatchCaseCheck.IsChecked = true;
                view.FindBox.Text = "fairly";
                view.ReplaceBox.Text = "FAIRLY";   // same length and case: rewritten in place
                await SettleCountAsync(view);

                var sawBusy = false;
                huge.PropertyChanged += (_, e) => sawBusy |= e.PropertyName == nameof(LargeFileViewModel.IsBusy) && huge.IsBusy;
                view.ReplaceAllButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                view.FindNextButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("Replacing...", view.FindInfo.Text);   // a find racing the rewrite could overwrite its result
                await HeadlessShell.SettleUntilAsync(() => view.FindInfo.Text?.EndsWith(" replaced", StringComparison.Ordinal) == true);

                Assert.True(sawBusy);
                Assert.DoesNotContain("fairly", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task HugeReplaceAll_FileNotWritable_ShowsTheFailureAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "notpad-findbar-readonly-" + Guid.NewGuid().ToString("N") + ".log");
        await WriteLargeTextFileAsync(path, lastLine: "beta");
        try
        {
            await RunHugeFindBarAsync(path, async (view, _) =>
            {
                File.SetAttributes(path, FileAttributes.ReadOnly);
                view.MatchCaseCheck.IsChecked = true;
                view.FindBox.Text = "beta";
                view.ReplaceBox.Text = "BETA";
                await SettleCountAsync(view);
                view.ReplaceAllButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessShell.SettleUntilAsync(() => view.FindInfo.Text?.StartsWith("Replace failed: ", StringComparison.Ordinal) == true);

                Assert.Contains("findError", view.FindInfo.Classes);
            });
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
    }

    /// <summary>Waits for the count the typed query started, so its result cannot overwrite what the test checks.</summary>
    private static Task SettleCountAsync(NoteEditorView view) =>
        HeadlessShell.SettleUntilAsync(() => view.FindInfo.Text?.EndsWith(" matches", StringComparison.Ordinal) == true);

    /// <summary>A find bar on its own window over a huge-file tab for <paramref name="path"/>, opened for replace.</summary>
    private static Task RunHugeFindBarAsync(string path, Func<NoteEditorView, LargeFileViewModel, Task> body) =>
        HeadlessShell.RunAsync(async (_, _, services) =>
        {
            NoteEditorView view = new();
            Window host = new() { Width = 900, Height = 400, Content = view };
            using var huge = new LargeFileViewModel(path, services.Log);
            try
            {
                await huge.InitializeAsync();
                Note note = new() { Title = "huge", Content = string.Empty, LinkedFilePath = path };
                using var tab = NoteTabViewModel.CreateHugeFile(note, huge, services.Notes, services.NoteRows, services.Languages, services.Dialogs, services.Log);

                host.Show();
                view.DataContext = tab;
                view.Invoke(EditorAction.Replace);
                Dispatcher.UIThread.RunJobs();
                await body(view, huge);
                view.DataContext = null;
            }
            finally
            {
                host.Close();
            }
        });

    /// <summary>Just past the huge-file threshold, with <paramref name="lastLine"/> at the very end.</summary>
    private static async Task WriteLargeTextFileAsync(string path, string lastLine)
    {
        var line = new UTF8Encoding(false).GetBytes("a fairly ordinary log line for the huge-file editor\n");
        await using var stream = File.Create(path);
        long written = 0;
        while (written <= NotPad.Core.AppConstants.LARGE_TEXT_FILE_BYTES)
        {
            await stream.WriteAsync(line);
            written += line.Length;
        }

        await stream.WriteAsync(new UTF8Encoding(false).GetBytes(lastLine + "\n"));
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }
}
