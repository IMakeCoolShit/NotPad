using System.ComponentModel;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The tab strip shows the open tabs of the folder the side panel's dropdown has selected, through the real shell off-screen.</summary>
public sealed class FolderTabsShellHeadlessTests
{
    private const int STORED_SCOPE_POLL_ATTEMPTS = 50;
    private const int STORED_SCOPE_POLL_MS = 100;

    [Fact]
    public Task SwitchingFolder_ShowsOnlyThatFoldersOpenTabsAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
            var w2 = await OpenNoteInAsync(viewModel, services, work, "w2");
            await OpenNoteInAsync(viewModel, services, home, "h1");

            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));

            Assert.Equal([w1.Id, w2.Id], VisibleIds(viewModel));
            Assert.Equal(4, viewModel.OpenTabs.Count);
            Assert.NotNull(viewModel.SelectedTab);
            Assert.Equal(work, viewModel.SelectedTab.FolderId);
        });

    [Fact]
    public Task SwitchingBack_ReturnsToTheFoldersLastActiveTabAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            await OpenNoteInAsync(viewModel, services, work, "w1");
            var w2 = await OpenNoteInAsync(viewModel, services, work, "w2");
            var h1 = await OpenNoteInAsync(viewModel, services, home, "h1");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            viewModel.SelectedTab = w2;

            await SelectScopeAsync(viewModel, NoteListScope.InFolder(home));
            Assert.Same(h1, viewModel.SelectedTab);
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));

            Assert.Same(w2, viewModel.SelectedTab);
        });

    [Fact]
    public Task HiddenTab_KeepsItsUnsavedTextAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
            await OpenNoteInAsync(viewModel, services, home, "h1");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            ((InMemoryDocument)w1.EditorDocument).InsertText(0, 0, "typed ");

            await SelectScopeAsync(viewModel, NoteListScope.InFolder(home));
            Assert.DoesNotContain(w1, viewModel.VisibleTabs);
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));

            Assert.Contains(w1, viewModel.VisibleTabs);
            Assert.StartsWith("typed ", w1.GetContentForSave(), StringComparison.Ordinal);

            // The folder switch already started a save of w1; the flush waits for it, so one read is enough.
            await viewModel.FlushPendingEditsAsync(CancellationToken.None);
            var stored = await services.NoteRows.GetAsync(w1.Id, CancellationToken.None);
            Assert.NotNull(stored);
            Assert.StartsWith("typed ", stored.Content, StringComparison.Ordinal);
        });

    [Fact]
    public Task EmptyFolder_HasNoActiveTab_AndNewNoteIsFiledThereAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var empty = await CreateFolderAsync(viewModel, services, "Empty");

            await SelectScopeAsync(viewModel, NoteListScope.InFolder(empty));
            Assert.Null(viewModel.SelectedTab);
            Assert.Empty(viewModel.VisibleTabs);

            await viewModel.NewNoteCommand.ExecuteAsync(null);

            var created = viewModel.SelectedTab;
            Assert.NotNull(created);
            Assert.Equal([created], viewModel.VisibleTabs);
            Assert.Equal(empty, created.FolderId);
            Assert.Equal(empty, (await services.NoteRows.GetAsync(created.Id, CancellationToken.None))?.FolderId);
        });

    [Fact]
    public Task OpeningNoteFromAnotherFolder_SwitchesTheDropdownAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
            var h1 = await CreateNoteAsync(services, home, "h1");
            await services.Notes.CloseTabAsync(h1, CancellationToken.None);
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));

            await viewModel.OpenNoteAsync(h1);

            Assert.Equal(NoteListScope.InFolder(home), viewModel.Folders.Scope);
            Assert.Equal(h1, viewModel.SelectedTab?.Id);
            Assert.Contains(viewModel.SelectedTab, viewModel.VisibleTabs);
            Assert.DoesNotContain(w1, viewModel.VisibleTabs);

            // Already open, but hidden behind Work.
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            Assert.Same(w1, viewModel.SelectedTab);

            await viewModel.OpenNoteAsync(h1);

            Assert.Equal(NoteListScope.InFolder(home), viewModel.Folders.Scope);
            Assert.Equal(h1, viewModel.SelectedTab?.Id);
            Assert.Equal([h1], VisibleIds(viewModel));
        });

    [Fact]
    public Task OpeningAnyNote_UnderAllNotes_DoesNotSwitchAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var h1 = await CreateNoteAsync(services, home, "h1");
            await services.Notes.CloseTabAsync(h1, CancellationToken.None);

            await viewModel.OpenNoteAsync(h1);

            Assert.Equal(NoteListScope.All, viewModel.Folders.Scope);
            Assert.Equal(h1, viewModel.SelectedTab?.Id);
            Assert.Equal(2, viewModel.VisibleTabs.Count);
        });

    [Fact]
    public Task MovingTheActiveNote_OutOfTheFolder_ActivatesTheNextVisibleTabAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
            var w2 = await OpenNoteInAsync(viewModel, services, work, "w2");
            var w3 = await OpenNoteInAsync(viewModel, services, work, "w3");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            viewModel.SelectedTab = w2;

            Assert.True(await viewModel.Folders.MoveNoteAsync(w2.Id, home));
            await HeadlessShell.SettleUntilAsync(() => !viewModel.VisibleTabs.Contains(w2));

            Assert.Equal(home, w2.FolderId);
            Assert.Same(w3, viewModel.SelectedTab);

            Assert.True(await viewModel.Folders.MoveNoteAsync(w3.Id, home));
            await HeadlessShell.SettleUntilAsync(() => !viewModel.VisibleTabs.Contains(w3));

            Assert.Same(w1, viewModel.SelectedTab);
            Assert.Equal([w1.Id], VisibleIds(viewModel));
            Assert.Equal(NoteListScope.InFolder(work), viewModel.Folders.Scope);
        });

    [Fact]
    public Task DeletingTheSelectedFolder_ShowsItsTabsUnderAllAsUnfiledAsync()
    {
        ScriptedDialogs dialogs = new() { ConfirmAnswer = true };
        return HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                var work = await CreateFolderAsync(viewModel, services, "Work");
                var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
                var w2 = await OpenNoteInAsync(viewModel, services, work, "w2");
                await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));

                await viewModel.Folders.DeleteFolderCommand.ExecuteAsync(viewModel.Folders.Selected);
                await HeadlessShell.SettleUntilAsync(() => w1.FolderId == null && w2.FolderId == null);

                Assert.Equal(NoteListScope.All, viewModel.Folders.Scope);
                Assert.Equal(viewModel.OpenTabs, viewModel.VisibleTabs);
                Assert.Equal(3, viewModel.VisibleTabs.Count);
            },
            dialogs);
    }

    [Fact]
    public Task MoveMadeElsewhere_MovesABackgroundTabAndFollowsTheActiveOneAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
            var w2 = await OpenNoteInAsync(viewModel, services, work, "w2");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            viewModel.SelectedTab = w1;

            // Straight to the store, as another process would: no NotesMoved event reaches the shell.
            Assert.True(await services.NoteRows.SetFolderAsync(w2.Id, home, CancellationToken.None));
            await HeadlessShell.SettleUntilAsync(() => w2.FolderId == home && !viewModel.VisibleTabs.Contains(w2));
            Assert.Same(w1, viewModel.SelectedTab);
            Assert.Equal(NoteListScope.InFolder(work), viewModel.Folders.Scope);

            // The note being edited is followed, not swapped for a neighbour under the caret.
            Assert.True(await services.NoteRows.SetFolderAsync(w1.Id, home, CancellationToken.None));
            await HeadlessShell.SettleUntilAsync(() => w1.FolderId == home && viewModel.Folders.Scope == NoteListScope.InFolder(home));
            Assert.Same(w1, viewModel.SelectedTab);
            Assert.Equal([w1.Id, w2.Id], VisibleIds(viewModel));
        });

    [Fact]
    public Task FolderReadInFlight_AcrossANewNote_KeepsItFiledAndActiveAsync() =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                ShellHeadlessTests.HookedNoteRepository? rows = null;
                var (window, viewModel, services) = await HeadlessShell.StartAsync(
                    wrapNoteRows: inner => rows = new ShellHeadlessTests.HookedNoteRepository(inner));
                try
                {
                    Assert.NotNull(rows);
                    await HeadlessShell.SettleUntilAsync(() => viewModel.OpenTabs.Count == 1);
                    var work = await CreateFolderAsync(viewModel, services, "Work");
                    await OpenNoteInAsync(viewModel, services, work, "w1");
                    var loose = await CreateNoteAsync(services, null, "loose");
                    await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));

                    // A tab-folder read starts (a move raises one) and is held while Ctrl+N creates and files a note.
                    TaskCompletionSource release = new();
                    var held = 0;
                    rows.BeforeListFolders = () =>
                    {
                        held++;
                        return release.Task;
                    };
                    Assert.True(await viewModel.Folders.MoveNoteAsync(loose, work));
                    await HeadlessShell.SettleUntilAsync(() => held > 0);

                    await viewModel.NewNoteCommand.ExecuteAsync(null);
                    var created = viewModel.SelectedTab;
                    Assert.NotNull(created);

                    rows.BeforeListFolders = null;
                    release.SetResult();
                    await HeadlessShell.PumpAsync(300);

                    Assert.Same(created, viewModel.SelectedTab);
                    Assert.Equal(work, created.FolderId);
                    Assert.Contains(created, viewModel.VisibleTabs);
                    Assert.Equal(NoteListScope.InFolder(work), viewModel.Folders.Scope);
                }
                finally
                {
                    await viewModel.ShutdownAsync();
                    window.Close();
                    viewModel.Dispose();
                    services.Dispose();
                }

                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task NewNoteFromTemplate_InAFolder_IsFiledThereAndStaysAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var template = await services.Notes.CreateWithContentAsync(
                AppConstants.TEMPLATE_TITLE_PREFIX + "Meeting", "agenda", openTab: false, CancellationToken.None);
            await OpenNoteInAsync(viewModel, services, work, "w1");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));

            var createdId = await viewModel.Daily.CreateFromTemplateAsync(template.Id, CancellationToken.None);

            Assert.NotNull(createdId);
            Assert.Equal(createdId, viewModel.SelectedTab?.Id);
            Assert.Equal(NoteListScope.InFolder(work), viewModel.Folders.Scope);
            Assert.Equal(work, viewModel.SelectedTab?.FolderId);
            Assert.Equal(work, (await services.NoteRows.GetAsync(createdId.Value, CancellationToken.None))?.FolderId);
        });

    [Fact]
    public Task OpeningANewFile_InAFolder_FilesItThereAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            await OpenNoteInAsync(viewModel, services, work, "w1");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            var path = WriteScratchFile("new file text");
            try
            {
                await viewModel.OpenFileIntoSelectedTabAsync(path);

                var opened = viewModel.SelectedTab;
                Assert.NotNull(opened);
                Assert.NotNull(opened.LinkedFilePath);
                Assert.Equal(NoteListScope.InFolder(work), viewModel.Folders.Scope);
                Assert.Equal(work, opened.FolderId);
                Assert.Equal(work, (await services.NoteRows.GetAsync(opened.Id, CancellationToken.None))?.FolderId);
            }
            finally
            {
                File.Delete(path);
            }
        });

    [Fact]
    public Task ReopenedFile_IsOpenAgain_AndItsTabFollowsAMoveAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            await OpenNoteInAsync(viewModel, services, work, "w1");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            var path = WriteScratchFile("linked text");
            try
            {
                await viewModel.OpenFileIntoSelectedTabAsync(path);
                var first = viewModel.SelectedTab;
                Assert.NotNull(first);
                var noteId = first.Id;
                await viewModel.CloseTabCommand.ExecuteAsync(null);
                Assert.False((await services.NoteRows.GetAsync(noteId, CancellationToken.None))?.IsOpen);

                // The same file again: the closed note it was linked to is reattached, and must be open again.
                await viewModel.OpenFileIntoSelectedTabAsync(path);
                var reopened = viewModel.SelectedTab;
                Assert.NotNull(reopened);
                Assert.Equal(noteId, reopened.Id);
                Assert.True((await services.NoteRows.GetAsync(noteId, CancellationToken.None))?.IsOpen);

                Assert.True(await viewModel.Folders.MoveNoteAsync(noteId, home));
                await HeadlessShell.SettleUntilAsync(() => reopened.FolderId == home && !viewModel.VisibleTabs.Contains(reopened));
                await SelectScopeAsync(viewModel, NoteListScope.InFolder(home));
                Assert.Equal([noteId], VisibleIds(viewModel));
            }
            finally
            {
                File.Delete(path);
            }
        });

    [Fact]
    public Task CaptureWithNoActiveNote_OpensOneInTheSelectedFolderAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var empty = await CreateFolderAsync(viewModel, services, "Empty");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(empty));
            Assert.Null(viewModel.SelectedTab);

            IShellHost host = viewModel;
            await host.OpenNoteForCaptureAsync(CancellationToken.None);

            var created = viewModel.SelectedTab;
            Assert.NotNull(created);
            Assert.Equal(empty, created.FolderId);
            Assert.Equal(created.Id, viewModel.Attachments.NoteId);
            Assert.Equal(NoteListScope.InFolder(empty), viewModel.Folders.Scope);

            // With a note active, nothing new is made.
            await host.OpenNoteForCaptureAsync(CancellationToken.None);
            Assert.Same(created, viewModel.SelectedTab);
            Assert.Single(viewModel.VisibleTabs);
        });

    [Fact]
    public Task RapidSwitching_StoresTheLastFolderAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");

            for (var round = 0; round < 5; round++)
            {
                await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
                await SelectScopeAsync(viewModel, NoteListScope.InFolder(home));
            }

            await WaitForStoredScopeAsync(services, home);
            await HeadlessShell.PumpAsync(300);
            var stored = await services.AppMeta.GetAsync(AppConstants.META_KEY_NOTE_LIST_SCOPE, CancellationToken.None);
            Assert.NotNull(stored);
            Assert.Contains(home.ToString("D"), stored, StringComparison.OrdinalIgnoreCase);
        });

    [Fact]
    public Task DeletingABackgroundNote_KeepsTheActiveTabAsync()
    {
        ScriptedDialogs dialogs = new() { ConfirmAnswer = true };
        return HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                var work = await CreateFolderAsync(viewModel, services, "Work");
                var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
                var w2 = await OpenNoteInAsync(viewModel, services, work, "w2");
                var w3 = await OpenNoteInAsync(viewModel, services, work, "w3");
                await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
                viewModel.SelectedTab = w1;

                await viewModel.DeleteNoteAsync(w3.Id);
                Assert.Same(w1, viewModel.SelectedTab);

                await viewModel.DeleteNoteAsync(w1.Id);
                Assert.Same(w2, viewModel.SelectedTab);
            },
            dialogs);
    }

    [Fact]
    public Task TabShortcuts_ActOnVisibleTabsOnlyAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
            await OpenNoteInAsync(viewModel, services, home, "h1");
            var w2 = await OpenNoteInAsync(viewModel, services, work, "w2");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            viewModel.SelectedTab = w2;

            viewModel.SelectNextTabCommand.Execute(null);
            Assert.Same(w1, viewModel.SelectedTab);

            viewModel.SelectPreviousTabCommand.Execute(null);
            Assert.Same(w2, viewModel.SelectedTab);

            viewModel.SelectTabAtCommand.Execute(1);
            Assert.Same(w1, viewModel.SelectedTab);

            viewModel.SelectTabAtCommand.Execute(9);
            Assert.Same(w2, viewModel.SelectedTab);

            viewModel.SelectTabAtCommand.Execute(3);
            Assert.Same(w2, viewModel.SelectedTab);
        });

    [Fact]
    public Task FolderSwitch_NeverPassesTheActiveTabThroughNullAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var empty = await CreateFolderAsync(viewModel, services, "Empty");
            await OpenNoteInAsync(viewModel, services, work, "w1");
            var h1 = await OpenNoteInAsync(viewModel, services, home, "h1");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            await HeadlessShell.PumpAsync(200);
            List<NoteTabViewModel?> changes = [];
            void OnChanged(object? sender, PropertyChangedEventArgs e)
            {
                if (e.PropertyName == nameof(MainWindowViewModel.SelectedTab))
                {
                    changes.Add(viewModel.SelectedTab);
                }
            }

            viewModel.PropertyChanged += OnChanged;
            try
            {
                await SelectScopeAsync(viewModel, NoteListScope.InFolder(home));
                await HeadlessShell.PumpAsync(200);
                Assert.Equal([h1], changes);

                changes.Clear();
                await SelectScopeAsync(viewModel, NoteListScope.InFolder(empty));
                await HeadlessShell.PumpAsync(200);
                Assert.Equal([null], changes);
            }
            finally
            {
                viewModel.PropertyChanged -= OnChanged;
            }
        });

    [Fact]
    public Task CloseOthers_And_CloseToTheRight_LeaveHiddenTabsOpenAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
            var w2 = await OpenNoteInAsync(viewModel, services, work, "w2");
            var h1 = await OpenNoteInAsync(viewModel, services, home, "h1");
            var w3 = await OpenNoteInAsync(viewModel, services, work, "w3");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));

            w1.RequestTabCommandCommand.Execute(TabCommand.CloseToTheRight);
            await HeadlessShell.SettleUntilAsync(() => !viewModel.OpenTabs.Contains(w2) && !viewModel.OpenTabs.Contains(w3));

            Assert.Contains(h1, viewModel.OpenTabs);
            Assert.Equal([w1.Id], VisibleIds(viewModel));

            var w4 = await OpenNoteInAsync(viewModel, services, work, "w4");
            w1.RequestTabCommandCommand.Execute(TabCommand.CloseOthers);
            await HeadlessShell.SettleUntilAsync(() => !viewModel.OpenTabs.Contains(w4));

            Assert.Contains(h1, viewModel.OpenTabs);
            Assert.Equal([w1.Id], VisibleIds(viewModel));
            Assert.Same(w1, viewModel.SelectedTab);
        });

    [Fact]
    public Task ClosingTheActiveTab_SelectsItsVisibleNeighbourAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var w1 = await OpenNoteInAsync(viewModel, services, work, "w1");
            var h1 = await OpenNoteInAsync(viewModel, services, home, "h1");
            var w2 = await OpenNoteInAsync(viewModel, services, work, "w2");
            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            viewModel.SelectedTab = w1;

            await viewModel.CloseTabCommand.ExecuteAsync(null);
            Assert.Same(w2, viewModel.SelectedTab);

            await viewModel.CloseTabCommand.ExecuteAsync(null);

            Assert.Null(viewModel.SelectedTab);
            Assert.Empty(viewModel.VisibleTabs);
            Assert.Contains(h1, viewModel.OpenTabs);
            Assert.Equal(NoteListScope.InFolder(work), viewModel.Folders.Scope);
        });

    [Fact]
    public Task Restart_RestoresEveryTabAndShowsTheSavedFoldersTabsAsync() =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var w1 = Guid.Empty;
                var h1 = Guid.Empty;
                await RunSessionAsync(async (viewModel, services) =>
                {
                    var work = await CreateFolderAsync(viewModel, services, "Work");
                    var home = await CreateFolderAsync(viewModel, services, "Home");
                    w1 = (await OpenNoteInAsync(viewModel, services, work, "w1")).Id;
                    h1 = (await OpenNoteInAsync(viewModel, services, home, "h1")).Id;
                    await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
                    await WaitForStoredScopeAsync(services, work);
                });

                await RunSessionAsync((viewModel, _) =>
                {
                    Assert.Contains(viewModel.OpenTabs, tab => tab.Id == w1);
                    Assert.Contains(viewModel.OpenTabs, tab => tab.Id == h1);
                    Assert.Equal([w1], VisibleIds(viewModel));
                    Assert.Equal(w1, viewModel.SelectedTab?.Id);
                    return Task.CompletedTask;
                });

                return true;
            },
            CancellationToken.None);

    /// <summary>Creates a folder and waits for the dropdown to list it, so the shell can switch to it.</summary>
    [Fact]
    public Task TodosPanel_FollowsAFolderSwitchAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(viewModel, services, "Work");
            var home = await CreateFolderAsync(viewModel, services, "Home");
            var workTab = await OpenNoteInAsync(viewModel, services, work, "w1\nwork item");
            var homeTab = await OpenNoteInAsync(viewModel, services, home, "h1\nhome item");
            Assert.True(workTab.TrySetLineFunction(1, "work item", LineFunction.None, LineFunction.ToDo));
            Assert.True(homeTab.TrySetLineFunction(1, "home item", LineFunction.None, LineFunction.ToDo));
            await viewModel.ShowTodosCommand.ExecuteAsync(null);
            var todos = viewModel.RightPanel.Todos!;

            await SelectScopeAsync(viewModel, NoteListScope.InFolder(work));
            await HeadlessShell.SettleUntilAsync(() => todos.AllItems.Count == 1);
            Assert.Equal("work item", todos.AllItems[0].Text);

            await SelectScopeAsync(viewModel, NoteListScope.InFolder(home));

            Assert.Equal("home item", Assert.Single(todos.AllItems).Text);
        });

    private static async Task<Guid> CreateFolderAsync(MainWindowViewModel viewModel, AppServices services, string name)
    {
        var result = await services.NoteFolders.CreateAsync(name, CancellationToken.None);
        Assert.NotNull(result.Folder);
        var id = result.Folder.Id;
        await HeadlessShell.SettleUntilAsync(() => viewModel.Folders.Items.Any(item => item.FolderId == id));
        return id;
    }

    /// <summary>A stored note filed in <paramref name="folderId"/>, holding <paramref name="content"/>; not opened in the shell.</summary>
    private static async Task<Guid> CreateNoteAsync(AppServices services, Guid? folderId, string content)
    {
        var note = await services.Notes.CreateInFolderAsync(folderId, CancellationToken.None);
        await services.Notes.SaveContentAsync(note.Id, content, 0, note.UpdatedUtc, CancellationToken.None);
        return note.Id;
    }

    /// <summary>Creates a note in <paramref name="folderId"/> and opens it in the shell, as a click on its row would.</summary>
    private static async Task<NoteTabViewModel> OpenNoteInAsync(MainWindowViewModel viewModel, AppServices services, Guid? folderId, string content)
    {
        var id = await CreateNoteAsync(services, folderId, content);
        await viewModel.OpenNoteAsync(id);
        var tab = viewModel.OpenTabs.Single(open => open.Id == id);
        Assert.Equal(folderId, tab.FolderId);
        return tab;
    }

    /// <summary>Waits for the dropdown to list the scope (it reloads on its own after a create), then picks it as the user would.</summary>
    private static async Task SelectScopeAsync(MainWindowViewModel viewModel, NoteListScope scope)
    {
        await HeadlessShell.SettleUntilAsync(() => viewModel.Folders.Items.Any(item => item.Matches(scope)));
        viewModel.Folders.Selected = viewModel.Folders.Items.Single(item => item.Matches(scope));
        Assert.Equal(scope, viewModel.Folders.Scope);
    }

    private static string WriteScratchFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"notpad-folder-tabs-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, content);
        return path;
    }

    private static List<Guid> VisibleIds(MainWindowViewModel viewModel) => viewModel.VisibleTabs.Select(tab => tab.Id).ToList();

    private static async Task WaitForStoredScopeAsync(AppServices services, Guid folderId)
    {
        for (var attempt = 0; attempt < STORED_SCOPE_POLL_ATTEMPTS; attempt++)
        {
            var stored = await services.AppMeta.GetAsync(AppConstants.META_KEY_NOTE_LIST_SCOPE, CancellationToken.None);
            if (stored != null && stored.Contains(folderId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await HeadlessShell.PumpAsync(STORED_SCOPE_POLL_MS);
        }

        Assert.Fail("The note list scope was not stored.");
    }

    private static async Task RunSessionAsync(Func<MainWindowViewModel, AppServices, Task> body)
    {
        var (window, viewModel, services) = await HeadlessShell.StartAsync();
        try
        {
            await HeadlessShell.SettleUntilAsync(() => viewModel.OpenTabs.Count >= 1);
            await body(viewModel, services);
        }
        finally
        {
            await viewModel.ShutdownAsync();
            window.Close();
            services.Dispose();
        }
    }
}
