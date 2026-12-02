using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.Core.Models;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The side panel's folder gestures in the real shell: the folder dropdown, its menu and keys, and the "Move to Folder" submenu.</summary>
public sealed class SidePanelFoldersHeadlessTests
{
    [Fact]
    public Task MoveToFolderSubmenu_ListsFoldersAndMovesNoteAsync() => HeadlessShell.RunAsync(async (window, viewModel, services) =>
    {
        var folderId = await CreateFolderAsync(viewModel, services, "Projects");
        var panel = window.GetVisualDescendants().OfType<SidePanelView>().Single();
        var noteList = panel.FindControl<ListBox>("NoteList")!;
        await HeadlessShell.SettleUntilAsync(() => noteList.GetRealizedContainers().Any());

        var rowGrid = noteList.GetRealizedContainers().First().GetVisualDescendants().OfType<Grid>().First(grid => grid.ContextMenu != null);
        var noteId = ((NoteListItemViewModel)rowGrid.DataContext!).Id;
        var menu = rowGrid.ContextMenu!;
        menu.Open(rowGrid);
        Dispatcher.UIThread.RunJobs();

        var move = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "moveToFolder"));
        Assert.True(move.IsVisible);
        var entries = move.Items.OfType<MenuItem>().ToList();
        Assert.Equal(["Projects", "Unfiled"], entries.Select(entry => (string)entry.Header!));

        entries[0].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.Close();
        await HeadlessShell.SettleUntilAsync(() => services.NoteRows.GetAsync(noteId, CancellationToken.None).GetAwaiter().GetResult()?.FolderId == folderId);
    });

    [Fact]
    public Task FolderPicker_IsADropdownOverTheFoldersAsync() => HeadlessShell.RunAsync(async (window, viewModel, services) =>
    {
        var panel = Panel(window);
        var picker = panel.FindControl<ComboBox>("FolderPicker");
        Assert.NotNull(picker);
        Assert.Null(panel.FindControl<ListBox>("FolderList"));

        var folderId = await CreateFolderAsync(viewModel, services, "Projects");

        var rows = picker.ItemsSource!.Cast<FolderItemViewModel>().ToList();
        Assert.Equal(["All notes", "Projects", "Unfiled"], rows.Select(row => row.DisplayName));

        picker.SelectedItem = rows[1];
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(NoteListScope.InFolder(folderId), viewModel.Folders.Scope);
        Assert.Same(rows[1], viewModel.Folders.Selected);
    });

    [Fact]
    public Task FolderPicker_KeepsItsSelectionAcrossAReloadAsync() => HeadlessShell.RunAsync(async (window, viewModel, services) =>
    {
        var picker = Panel(window).FindControl<ComboBox>("FolderPicker")!;
        var folderId = await CreateFolderAsync(viewModel, services, "Projects");
        picker.SelectedItem = FindRow(viewModel, folderId);
        Dispatcher.UIThread.RunJobs();

        var otherId = (await services.NoteFolders.CreateAsync("Archive", CancellationToken.None)).Folder!.Id;
        await HeadlessShell.SettleUntilAsync(() => viewModel.Folders.Items.Any(item => item.FolderId == otherId));

        var selected = Assert.IsType<FolderItemViewModel>(picker.SelectedItem);
        Assert.Equal(folderId, selected.FolderId);
        Assert.Same(FindRow(viewModel, folderId), selected);
        Assert.Equal(NoteListScope.InFolder(folderId), viewModel.Folders.Scope);
    });

    [Fact]
    public Task FolderPicker_F2RenamesAndDeleteDeletesTheSelectedFolderAsync()
    {
        ScriptedDialogs dialogs = new() { ConfirmAnswer = true };
        dialogs.PromptAnswers.Enqueue("Renamed");

        return HeadlessShell.RunAsync(
            async (window, viewModel, services) =>
            {
                var picker = Panel(window).FindControl<ComboBox>("FolderPicker")!;
                var folderId = await CreateFolderAsync(viewModel, services, "Projects");

                // "All notes" is not a folder: F2 asks nothing.
                PressKey(picker, Key.F2);
                await HeadlessShell.PumpAsync(50);
                Assert.Empty(dialogs.Prompts);

                picker.SelectedItem = FindRow(viewModel, folderId);
                Dispatcher.UIThread.RunJobs();

                PressKey(picker, Key.F2);
                await HeadlessShell.SettleUntilAsync(() => FolderNamed(services, "Renamed") != null);
                Assert.Equal("Projects", Assert.Single(dialogs.Prompts).Initial);
                Assert.Equal(NoteListScope.InFolder(folderId), viewModel.Folders.Scope);

                PressKey(picker, Key.Delete);
                await HeadlessShell.SettleUntilAsync(() => FolderNamed(services, "Renamed") == null && viewModel.Folders.Scope.Kind == NoteListScopeKind.All);
                Assert.Single(dialogs.Confirms);
            },
            dialogs);
    }

    [Fact]
    public Task FolderMenu_RenameAndDeleteAreDisabledForPseudoFoldersAsync() => HeadlessShell.RunAsync(async (window, viewModel, services) =>
    {
        var panel = Panel(window);
        var button = panel.FindControl<Button>("FolderMenuButton")!;
        var flyout = (MenuFlyout)button.Flyout!;
        var items = flyout.Items.OfType<MenuItem>().ToList();
        var folderId = await CreateFolderAsync(viewModel, services, "Projects");

        // The items take the folder list as their DataContext when the menu opens, as a click opens it.
        flyout.ShowAt(button);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(3, items.Count);
        Assert.True(items[0].IsEnabled);
        Assert.False(items[1].IsEnabled);
        Assert.False(items[2].IsEnabled);

        viewModel.Folders.Selected = FindRow(viewModel, folderId);
        Dispatcher.UIThread.RunJobs();
        Assert.True(items[1].IsEnabled);
        Assert.True(items[2].IsEnabled);

        viewModel.Folders.Selected = viewModel.Folders.Items[^1];
        Dispatcher.UIThread.RunJobs();
        Assert.False(items[1].IsEnabled);
        Assert.False(items[2].IsEnabled);

        flyout.Hide();
    });

    private static SidePanelView Panel(Window window) => window.GetVisualDescendants().OfType<SidePanelView>().Single();

    private static FolderItemViewModel FindRow(MainWindowViewModel viewModel, Guid folderId) =>
        viewModel.Folders.Items.Single(item => item.FolderId == folderId);

    private static NoteFolder? FolderNamed(AppServices services, string name) =>
        services.NoteFolders.ListAsync(CancellationToken.None).GetAwaiter().GetResult().FirstOrDefault(folder => folder.Name == name);

    private static void PressKey(Control target, Key key)
    {
        target.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task<Guid> CreateFolderAsync(MainWindowViewModel viewModel, AppServices services, string name)
    {
        var id = (await services.NoteFolders.CreateAsync(name, CancellationToken.None)).Folder!.Id;
        await HeadlessShell.SettleUntilAsync(() => viewModel.Folders.Items.Any(item => item.FolderId == id));
        Assert.Equal(NoteListScopeKind.All, viewModel.Folders.Scope.Kind);
        return id;
    }
}
