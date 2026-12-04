using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Core.Models;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>Back and Forward between notes through the real shell off-screen: history, places, keys, mouse buttons and the tab-bar arrows.</summary>
public sealed class BackForwardShellHeadlessTests
{
    private const int LONG_NOTE_LINES = 400;
    private const long CARET_LINE = 250;
    private const int CARET_COLUMN = 3;
    private const long TOP_LINE = 240;

    [Fact]
    public Task OpenNote_ThenBack_RestoresCaretAndScrollAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var origin = await PrepareOriginAsync(window, viewModel);
            var other = await services.Notes.CreateWithContentAsync("Other", "Other\nbody", openTab: false, CancellationToken.None);

            await viewModel.OpenNoteAsync(other.Id);
            Assert.Equal(other.Id, viewModel.SelectedTab?.Id);
            Assert.True(viewModel.CanGoBack);

            await viewModel.GoBackCommand.ExecuteAsync(null);

            Assert.Same(origin, viewModel.SelectedTab);
            AssertOriginPlace(window);
            Assert.False(viewModel.CanGoBack);
            Assert.True(viewModel.CanGoForward);
        });

    [Fact]
    public Task OpenNote_TwiceAtOnce_OpensOneTabAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var other = await services.Notes.CreateWithContentAsync("Other", "Other\nbody", openTab: false, CancellationToken.None);
            var tabsBefore = viewModel.OpenTabs.Count;

            await Task.WhenAll(viewModel.OpenNoteAsync(other.Id), viewModel.OpenNoteAsync(other.Id));

            Assert.Equal(tabsBefore + 1, viewModel.OpenTabs.Count);
            Assert.Equal(other.Id, viewModel.SelectedTab?.Id);
        });

    [Fact]
    public Task Back_ThenForward_ReturnsAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var origin = await PrepareOriginAsync(window, viewModel);
            var other = await services.Notes.CreateWithContentAsync("Other", "Other\nbody", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(other.Id);

            await viewModel.GoBackCommand.ExecuteAsync(null);
            Assert.Same(origin, viewModel.SelectedTab);
            await viewModel.GoForwardCommand.ExecuteAsync(null);

            Assert.Equal(other.Id, viewModel.SelectedTab?.Id);
            Assert.True(viewModel.CanGoBack);
            Assert.False(viewModel.CanGoForward);

            await viewModel.GoBackCommand.ExecuteAsync(null);
            AssertOriginPlace(window);
        });

    [Fact]
    public Task NewJumpAfterBack_ClearsForwardAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var b = await services.Notes.CreateWithContentAsync("B", "B", openTab: false, CancellationToken.None);
            var c = await services.Notes.CreateWithContentAsync("C", "C", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(b.Id);
            await viewModel.GoBackCommand.ExecuteAsync(null);
            Assert.True(viewModel.CanGoForward);

            await viewModel.OpenNoteAsync(c.Id);

            Assert.False(viewModel.CanGoForward);
            Assert.True(viewModel.CanGoBack);
        });

    [Fact]
    public Task TabClick_IsNotRecordedAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var origin = viewModel.SelectedTab!;
            var b = await services.Notes.CreateWithContentAsync("B", "B", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(b.Id);
            var bTab = viewModel.SelectedTab!;
            await viewModel.GoBackCommand.ExecuteAsync(null);
            Assert.False(viewModel.CanGoBack);

            viewModel.SelectedTab = bTab;
            viewModel.SelectedTab = origin;
            await HeadlessShell.PumpAsync(50);

            Assert.False(viewModel.CanGoBack);
            Assert.True(viewModel.CanGoForward);
        });

    [Fact]
    public Task Back_ToDeletedNote_SkipsItAsync()
    {
        ScriptedDialogs dialogs = new() { ConfirmAnswer = true };
        return HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                var origin = viewModel.SelectedTab!;
                var b = await services.Notes.CreateWithContentAsync("B", "B", openTab: false, CancellationToken.None);
                var c = await services.Notes.CreateWithContentAsync("C", "C", openTab: false, CancellationToken.None);
                var d = await services.Notes.CreateWithContentAsync("D", "D", openTab: false, CancellationToken.None);
                await viewModel.OpenNoteAsync(b.Id);
                await viewModel.OpenNoteAsync(c.Id);
                await viewModel.OpenNoteAsync(d.Id);

                // B through the shell; C behind its back, after its tab was closed.
                await viewModel.DeleteNoteAsync(b.Id);
                viewModel.SelectedTab = viewModel.FindOpenTab(c.Id);
                await viewModel.CloseTabCommand.ExecuteAsync(null);
                await services.Notes.DeleteAsync(c.Id, CancellationToken.None);
                viewModel.SelectedTab = viewModel.FindOpenTab(d.Id);

                await viewModel.GoBackCommand.ExecuteAsync(null);

                Assert.Same(origin, viewModel.SelectedTab);
                Assert.False(viewModel.CanGoBack);
                Assert.Null(viewModel.FindOpenTab(c.Id));
            },
            dialogs);
    }

    [Fact]
    public Task Back_ToClosedNote_ReopensItAtThePlaceAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var origin = await PrepareOriginAsync(window, viewModel);
            var originId = origin.Id;
            var other = await services.Notes.CreateWithContentAsync("Other", "Other\nbody", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(other.Id);
            var otherTab = viewModel.SelectedTab;

            viewModel.SelectedTab = origin;
            await viewModel.CloseTabCommand.ExecuteAsync(null);
            Assert.Null(viewModel.FindOpenTab(originId));
            viewModel.SelectedTab = otherTab;

            await viewModel.GoBackCommand.ExecuteAsync(null);

            Assert.Equal(originId, viewModel.SelectedTab?.Id);
            Assert.Equal(LONG_NOTE_LINES, viewModel.SelectedTab!.EditorDocument.LineCount);
            AssertOriginPlace(window);
        });

    [Fact]
    public Task Back_ToNoteInHiddenFolder_SwitchesFolderAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var w1 = await CreateNoteAsync(services, work, "w1");
            var h1 = await CreateNoteAsync(services, home, "h1");
            await HeadlessShell.SettleUntilAsync(() => viewModel.Folders.Items.Any(item => item.Matches(NoteListScope.InFolder(work))));
            viewModel.Folders.Selected = viewModel.Folders.Items.Single(item => item.Matches(NoteListScope.InFolder(work)));
            await viewModel.OpenNoteAsync(w1);
            await viewModel.OpenNoteAsync(h1);
            Assert.Equal(NoteListScope.InFolder(home), viewModel.Folders.Scope);

            await viewModel.GoBackCommand.ExecuteAsync(null);

            Assert.Equal(w1, viewModel.SelectedTab?.Id);
            Assert.Equal(NoteListScope.InFolder(work), viewModel.Folders.Scope);
            Assert.Contains(viewModel.SelectedTab, viewModel.VisibleTabs);
        });

    [Fact]
    public Task AltLeft_InEditor_GoesBackAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var origin = viewModel.SelectedTab!;
            var other = await services.Notes.CreateWithContentAsync("Other", "Other\nbody text", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(other.Id);
            var editor = window.EditorHost.Editor;
            editor.MoveCaretTo(1, 4);
            editor.Focus();
            Dispatcher.UIThread.RunJobs();

            HeadlessShell.Press(window, PhysicalKey.ArrowLeft, RawInputModifiers.Alt);
            await HeadlessShell.SettleUntilAsync(() => ReferenceEquals(viewModel.SelectedTab, origin));

            // The press was Back, not a caret move in the note it left.
            Assert.Equal(4, viewModel.FindOpenTab(other.Id)!.CaretOffset - "Other\n".Length);
        });

    [Fact]
    public Task AltLeft_InFindTextBox_IsNotTakenAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var other = await services.Notes.CreateWithContentAsync("Other", "Other", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(other.Id);
            window.EditorHost.Invoke(EditorAction.Find);
            Dispatcher.UIThread.RunJobs();
            var findBox = window.EditorHost.FindBox;
            findBox.Text = "two words";
            findBox.Focus();
            findBox.CaretIndex = findBox.Text.Length;
            Dispatcher.UIThread.RunJobs();

            HeadlessShell.Press(window, PhysicalKey.ArrowLeft, RawInputModifiers.Alt);
            await HeadlessShell.PumpAsync(50);

            Assert.Equal(other.Id, viewModel.SelectedTab?.Id);
            Assert.True(viewModel.CanGoBack);
        });

    [Fact]
    public Task AltRight_GoesForwardAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var other = await services.Notes.CreateWithContentAsync("Other", "Other", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(other.Id);
            await viewModel.GoBackCommand.ExecuteAsync(null);
            window.EditorHost.Editor.Focus();
            Dispatcher.UIThread.RunJobs();

            HeadlessShell.Press(window, PhysicalKey.ArrowRight, RawInputModifiers.Alt);

            await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab?.Id == other.Id);
            Assert.False(viewModel.CanGoForward);
        });

    [Fact]
    public Task MouseXButton1_GoesBack_XButton2_GoesForwardAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var origin = viewModel.SelectedTab!;
            var other = await services.Notes.CreateWithContentAsync("Other", "Other", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(other.Id);
            var point = window.EditorHost.Editor.TranslatePoint(new Point(40, 40), window) ?? new Point(400, 200);

            window.MouseDown(point, MouseButton.XButton1, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.XButton1, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => ReferenceEquals(viewModel.SelectedTab, origin));

            window.MouseDown(point, MouseButton.XButton2, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.XButton2, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab?.Id == other.Id);
        });

    [Fact]
    public Task BackForwardButtons_DisabledWithNoHistory_EnabledAfterJumpAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var back = window.FindControl<Button>("BackButton")!;
            var forward = window.FindControl<Button>("ForwardButton")!;
            Assert.False(back.IsEnabled);
            Assert.False(forward.IsEnabled);
            Assert.Equal("Back (Alt+Left)", ToolTip.GetTip(back));
            Assert.Equal("Forward (Alt+Right)", ToolTip.GetTip(forward));

            var other = await services.Notes.CreateWithContentAsync("Other", "Other", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(other.Id);
            Dispatcher.UIThread.RunJobs();

            Assert.True(back.IsEnabled);
            Assert.False(forward.IsEnabled);
        });

    [Fact]
    public Task BackButton_Click_GoesBackAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            var origin = viewModel.SelectedTab!;
            var other = await services.Notes.CreateWithContentAsync("Other", "Other", openTab: false, CancellationToken.None);
            await viewModel.OpenNoteAsync(other.Id);
            Dispatcher.UIThread.RunJobs();

            var back = window.FindControl<Button>("BackButton")!;
            var center = back.TranslatePoint(new Point(back.Bounds.Width / 2, back.Bounds.Height / 2), window) ?? default;
            window.MouseDown(center, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(center, MouseButton.Left, RawInputModifiers.None);

            await HeadlessShell.SettleUntilAsync(() => ReferenceEquals(viewModel.SelectedTab, origin));
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.FindControl<Button>("ForwardButton")!.IsEnabled);
        });

    /// <summary>Fills the starting tab with a long text and puts its caret and scroll where Back must bring them back to.</summary>
    private static async Task<NoteTabViewModel> PrepareOriginAsync(MainWindow window, MainWindowViewModel viewModel)
    {
        var origin = viewModel.SelectedTab!;
        ((InMemoryDocument)origin.EditorDocument).InsertText(
            0, 0, string.Join("\n", Enumerable.Range(0, LONG_NOTE_LINES).Select(i => "line " + i)));
        await HeadlessShell.PumpAsync(50);
        window.EditorHost.Editor.RestoreView(CARET_LINE, CARET_COLUMN, TOP_LINE);
        Dispatcher.UIThread.RunJobs();
        return origin;
    }

    private static void AssertOriginPlace(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        var editor = window.EditorHost.Editor;
        Assert.Equal((CARET_LINE, CARET_COLUMN), editor.CaretPosition);
        Assert.Equal(TOP_LINE, editor.FirstVisibleDocumentLine);
    }

    private static async Task<Guid> CreateFolderAsync(MainWindowViewModel viewModel, AppServices services, string name)
    {
        var result = await services.NoteFolders.CreateAsync(name, CancellationToken.None);
        Assert.NotNull(result.Folder);
        var id = result.Folder.Id;
        await HeadlessShell.SettleUntilAsync(() => viewModel.Folders.Items.Any(item => item.FolderId == id));
        return id;
    }

    private static async Task<Guid> CreateNoteAsync(AppServices services, Guid folderId, string content)
    {
        var note = await services.Notes.CreateInFolderAsync(folderId, CancellationToken.None);
        await services.Notes.SaveContentAsync(note.Id, content, 0, note.UpdatedUtc, CancellationToken.None);
        return note.Id;
    }
}
