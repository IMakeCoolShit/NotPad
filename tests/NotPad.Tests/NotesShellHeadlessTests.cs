using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.LargeFiles;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Storage;
using NotPad.Models;
using NotPad.Services;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>Quick capture to the Inbox, today's note and the per-note Todos panel, through the real shell off-screen.</summary>
public sealed class NotesShellHeadlessTests
{
    private const int TARGET_POLL_ATTEMPTS = 50;
    private const int TARGET_POLL_MS = 100;

    [Fact]
    public Task QuickCapture_EnterAppendsToTheInboxWithoutActivatingTheShellAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            window.WindowState = WindowState.Minimized;
            var capture = await viewModel.EnsureQuickCaptureAsync();
            Assert.True(capture.IsInboxTarget);

            capture.Text = "buy milk";
            await capture.CommitCommand.ExecuteAsync(null);

            var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
            var inbox = await services.NoteRows.GetAsync(inboxId, CancellationToken.None);
            Assert.NotNull(inbox);
            Assert.Equal("buy milk\n", inbox.Content);
            Assert.Equal(string.Empty, capture.Text);
            Assert.Equal(WindowState.Minimized, window.WindowState);
            Assert.NotEqual(inboxId, viewModel.SelectedTab?.Id);
        });

    [Fact]
    public Task QuickCapture_InboxOpenWithUnsavedEdits_AppendsThroughTheTabWithoutAConflictFileAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
            await viewModel.OpenNoteAsync(inboxId);
            var tab = viewModel.OpenTabs.Single(open => open.Id == inboxId);
            ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "typed, not saved yet");

            var capture = await viewModel.EnsureQuickCaptureAsync();
            capture.Text = "jot";
            await capture.CommitCommand.ExecuteAsync(null);

            Assert.Equal("typed, not saved yet\njot\n", tab.GetContentForSave());
            await tab.FlushAsync(CancellationToken.None);
            var stored = await services.NoteRows.GetAsync(inboxId, CancellationToken.None);
            Assert.NotNull(stored);
            Assert.Equal(tab.GetContentForSave(), stored.Content);
            Assert.Empty(ConflictFiles(services));
        });

    [Fact]
    public Task QuickCapture_FailureShowsAStickyStatusNotADialogAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            CountingDialogs dialogs = new();
            List<string> sticky = [];
            using QuickNoteDraftStore drafts = new(services.Paths, services.Log);
            QuickCaptureViewModel capture = new(
                viewModel.QuickNotes,
                viewModel.Attachments,
                () => viewModel.SelectedTab,
                new FailingWriter(),
                viewModel.Inbox,
                viewModel.NotesPreferences,
                drafts,
                viewModel.CreateNotePicker(),
                sticky.Add,
                dialogs,
                services.Log);
            capture.Target = QuickCaptureTarget.Inbox;

            capture.Text = "lost?";
            await capture.CommitCommand.ExecuteAsync(null);

            Assert.Equal(0, dialogs.ErrorCount);
            Assert.Single(sticky);
            Assert.Equal(sticky[0], capture.StatusText);
            Assert.Equal("lost?", capture.Text);
        });

    [Fact]
    public Task QuickCapture_TargetPicked_PersistsAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();

            await capture.OpenPickerCommand.ExecuteAsync(null);
            capture.Picker.MoveSelection(1);
            Assert.Equal(NotePickerItemKind.CurrentNote, capture.Picker.SelectedItem?.Kind);
            await capture.Picker.PickSelectedCommand.ExecuteAsync(null);
            Assert.False(capture.IsInboxTarget);
            Assert.Equal(viewModel.SelectedTab?.Title, capture.TargetTitle);

            // The save runs off the UI thread; poll it with awaits, since blocking here would deadlock the dispatcher.
            QuickCaptureTarget? stored = null;
            for (var attempt = 0; attempt < TARGET_POLL_ATTEMPTS && stored != QuickCaptureTarget.CurrentNote; attempt++)
            {
                await HeadlessShell.PumpAsync(TARGET_POLL_MS);
                stored = await ReadTargetAsync(services);
            }

            Assert.Equal(QuickCaptureTarget.CurrentNote, stored);
        });

    [Fact]
    public Task DailyNote_CtrlShiftD_OpensTodaysNoteAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            var today = DailyNoteNames.TitleFor(DateOnly.FromDateTime(DateTime.Now));

            HeadlessShell.Press(window, PhysicalKey.D, RawInputModifiers.Control | RawInputModifiers.Shift);
            await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab?.Title == today);

            HeadlessShell.Press(window, PhysicalKey.D, RawInputModifiers.Control | RawInputModifiers.Shift);
            await HeadlessShell.PumpAsync(300);
            Assert.Single(viewModel.OpenTabs, tab => tab.Title == today);
        });

    [Fact]
    public Task Template_InsertedAtTheCaretOfTheCurrentNoteAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var template = await services.Notes.CreateWithContentAsync(
                AppConstants.TEMPLATE_TITLE_PREFIX + "Sign-off", "Thanks, {{title}}", openTab: false, CancellationToken.None);
            var tab = viewModel.SelectedTab!;
            ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "Release");

            var inserted = await viewModel.Daily.InsertTemplateAsync(template.Id, viewModel.View!, "Release", () => true, CancellationToken.None);

            Assert.True(inserted);
            Assert.Contains("Thanks, Release", tab.GetContentForSave(), StringComparison.Ordinal);
        });

    [Fact]
    public Task Template_TabSwitchedWhileItLoads_IsNotInsertedIntoTheOtherNoteAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var template = await services.Notes.CreateWithContentAsync(
                AppConstants.TEMPLATE_TITLE_PREFIX + "Sign-off", "Thanks, {{title}}", openTab: false, CancellationToken.None);
            var asked = viewModel.SelectedTab!;
            await viewModel.NewNoteCommand.ExecuteAsync(null);
            var other = viewModel.SelectedTab!;
            viewModel.SelectedTab = asked;

            var insert = viewModel.InsertTemplateCommand.ExecuteAsync(template.Id.ToString("D"));
            viewModel.SelectedTab = other;
            await insert;

            Assert.DoesNotContain("Thanks", other.GetContentForSave(), StringComparison.Ordinal);
            Assert.DoesNotContain("Thanks", asked.GetContentForSave(), StringComparison.Ordinal);
        });

    [Fact]
    public Task Todos_CtrlShiftL_ShowsThePanelAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            HeadlessShell.Press(window, PhysicalKey.L, RawInputModifiers.Control | RawInputModifiers.Shift);

            await HeadlessShell.SettleUntilAsync(() => viewModel.IsQuickNotesVisible && viewModel.RightPanel.SelectedTab == RightPanelTab.Todos);
            Assert.True(viewModel.RightPanel.Todos?.IsActive);
        });

    [Fact]
    public Task TodosPanel_FollowsTheActiveTabAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var first = viewModel.SelectedTab!;
            var firstDocument = (InMemoryDocument)first.EditorDocument;
            firstDocument.InsertText(0, 0, "First\nalpha");
            firstDocument.SetFunctions(1, [LineFunction.ToDo]);
            var other = await services.Notes.CreateWithContentAsync("Second", "Second\nbeta\ngamma", openTab: false, CancellationToken.None);
            await viewModel.ShowTodosCommand.ExecuteAsync(null);
            var todos = viewModel.RightPanel.Todos!;
            await HeadlessShell.SettleUntilAsync(() => todos.IsActive && todos.AllItems.Count == 1);

            await viewModel.OpenNoteAsync(other.Id);
            var otherDocument = (InMemoryDocument)viewModel.SelectedTab!.EditorDocument;
            otherDocument.SetFunctions(1, [LineFunction.Done, LineFunction.ToDo]);
            todos.Rescan();

            Assert.Equal(["gamma", "beta"], todos.AllItems.Select(item => item.Text));
            Assert.Equal(1, todos.OpenCount);

            viewModel.SelectedTab = first;

            Assert.Equal("alpha", Assert.Single(todos.AllItems).Text);
        });

    [Fact]
    public Task TodosPanel_StateMenu_SetsFunctionAndUndoRestoresAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var tab = viewModel.SelectedTab!;
            var document = (InMemoryDocument)tab.EditorDocument;
            document.InsertText(0, 0, "Plan\nship it");
            document.SetFunctions(1, [LineFunction.ToDo]);
            await viewModel.ShowTodosCommand.ExecuteAsync(null);
            var todos = viewModel.RightPanel.Todos!;
            await HeadlessShell.SettleUntilAsync(() => todos.AllItems.Count == 1);

            todos.AllItems[0].SetStateCommand.Execute(LineFunction.Done);

            Assert.Equal("Plan\nship it", tab.GetContentForSave());
            Assert.Equal(LineFunction.Done, tab.GetLineFunction(1));
            Assert.True(Assert.Single(todos.AllItems).IsDone);

            tab.EditorDocument.Undo();
            await HeadlessShell.SettleUntilAsync(() => todos.AllItems.Count == 1 && !todos.AllItems[0].IsDone);
            Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));

            await tab.FlushAsync(CancellationToken.None);
            var stored = await services.NoteRows.GetAsync(tab.Id, CancellationToken.None);
            Assert.Equal(tab.GetContentForSave(), stored?.Content);
            Assert.True(tab.HasEquivalentLineFunctions(stored?.LineFunctions));
            Assert.Empty(ConflictFiles(services));
        });

    [Fact]
    public Task TodosPanel_ClickText_SelectsThatLineInTheEditorAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            var tab = viewModel.SelectedTab!;
            var document = (InMemoryDocument)tab.EditorDocument;
            document.InsertText(0, 0, "Plan\nmore\nship it");
            document.SetFunctions(2, [LineFunction.InProgress]);
            await viewModel.ShowTodosCommand.ExecuteAsync(null);
            var todos = viewModel.RightPanel.Todos!;
            await HeadlessShell.SettleUntilAsync(() => todos.AllItems.Count == 1);

            todos.AllItems[0].SelectCommand.Execute(null);

            Assert.Equal((2L, 0, 2L, "ship it".Length), window.EditorHost.Editor.Selection);
        });

    [Fact]
    public Task TodosPanel_SettingAFunction_AppearsLiveAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, _) =>
        {
            var tab = viewModel.SelectedTab!;
            await viewModel.ShowTodosCommand.ExecuteAsync(null);
            var todos = viewModel.RightPanel.Todos!;
            await HeadlessShell.SettleUntilAsync(() => todos.IsActive && todos.EmptyText == TodoPanelViewModel.NO_TODOS_TEXT);

            var document = (InMemoryDocument)tab.EditorDocument;
            document.InsertText(0, 0, "Plan\n- [ ] typed\ncall back");
            await HeadlessShell.PumpAsync(600);
            Assert.Empty(todos.AllItems);   // typed checkboxes are plain text

            document.SetFunctions(2, [LineFunction.ToDo]);

            await HeadlessShell.SettleUntilAsync(() => todos.AllItems.Count == 1);
            Assert.Equal("call back", todos.AllItems[0].Text);
            Assert.False(todos.HasEmptyText);
        });

    [Fact]
    public Task Templates_ListedInTheMenus_InsertAndNewNoteWorkAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            Assert.False(viewModel.HasTemplates);
            var template = await services.Notes.CreateWithContentAsync(
                AppConstants.TEMPLATE_TITLE_PREFIX + "Standup", "Standup {{title}}\n", openTab: false, CancellationToken.None);
            await viewModel.RefreshTemplatesAsync(CancellationToken.None);

            Assert.True(viewModel.HasTemplates);
            var insert = Assert.Single(viewModel.InsertTemplateChoices);
            Assert.Equal("Standup", insert.Label);
            Assert.Equal(template.Id.ToString("D"), insert.Parameter);
            Assert.Single(viewModel.NewFromTemplateChoices);

            var tab = viewModel.SelectedTab!;
            ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "Monday");
            await tab.FlushAsync(CancellationToken.None);
            Assert.Equal("Monday", tab.Title);
            insert.Command.Execute(insert.Parameter);
            await HeadlessShell.SettleUntilAsync(() => tab.GetContentForSave().Contains("Standup Monday", StringComparison.Ordinal));

            var created = viewModel.NewFromTemplateChoices[0];
            created.Command.Execute(created.Parameter);
            await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab?.Title == "Standup Standup");
        });

    [Fact]
    public Task Templates_UnsavedTypingInAnOpenTemplate_IsUsedAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var template = await services.Notes.CreateWithContentAsync(
                AppConstants.TEMPLATE_TITLE_PREFIX + "Standup", "old", openTab: false, CancellationToken.None);
            await viewModel.RefreshTemplatesAsync(CancellationToken.None);
            await viewModel.OpenNoteAsync(template.Id);
            var templateTab = viewModel.SelectedTab!;
            Assert.Equal(template.Id, templateTab.Id);

            // Typed within the autosave debounce: not in the row yet.
            ((InMemoryDocument)templateTab.EditorDocument).InsertText(0, "old".Length, " and new");
            Assert.True(templateTab.HasPendingEdits);

            var created = Assert.Single(viewModel.NewFromTemplateChoices);
            created.Command.Execute(created.Parameter);

            await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { } tab && tab.Id != template.Id);
            Assert.Equal("old and new", viewModel.SelectedTab!.GetContentForSave());
        });

    [Fact]
    public Task CtrlP_ParksTheWindowKeys_AndEscapeRestoresThemAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            var bindings = window.KeyBindings.Count;

            HeadlessShell.Press(window, PhysicalKey.P, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => viewModel.Switcher.IsOpen && HeadlessShell.IsFocused(window, nameof(MainWindow.SwitcherQueryBox)));
            Assert.Empty(window.KeyBindings);

            HeadlessShell.Press(window, PhysicalKey.Escape, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => !viewModel.Switcher.IsOpen);
            Assert.Equal(bindings, window.KeyBindings.Count);
        });

    [Fact]
    public Task OpenNoteAt_OpensAClosedNoteAndSelectsItAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var note = await services.Notes.CreateAsync("Target", cancellationToken: CancellationToken.None);
            await services.Notes.SaveContentAsync(note.Id, "Target\nsecond\nthird", 0, CancellationToken.None);
            await services.Notes.CloseTabAsync(note.Id, CancellationToken.None);

            INoteNavigator navigator = viewModel;
            var opened = await navigator.OpenNoteAtAsync(note.Id, 3, CancellationToken.None);

            Assert.True(opened);
            Assert.Equal(note.Id, viewModel.SelectedTab?.Id);
        });

    [Fact]
    public Task FolderScope_FiltersListAndSearchAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(services, "Work");
            await SaveNoteAsync(services, work, "alpha work");
            await SaveNoteAsync(services, null, "alpha home");

            await SelectFolderAsync(viewModel, work);
            await HeadlessShell.SettleUntilAsync(() => Titles(viewModel).SequenceEqual(["alpha work"]));

            viewModel.SearchTerm = "alpha";
            await HeadlessShell.PumpAsync(400);
            await HeadlessShell.SettleUntilAsync(() => Titles(viewModel).SequenceEqual(["alpha work"]));
            Assert.Equal(1, viewModel.TotalNoteCount);

            viewModel.Folders.Selected = viewModel.Folders.Items.Single(item => item.Kind == NoteListScopeKind.All);
            await HeadlessShell.SettleUntilAsync(() => Titles(viewModel).Count == 2);
        });

    [Fact]
    public Task Delete_LastNoteInASearch_DoesNotCreateAnUntitledNoteAsync()
    {
        ScriptedDialogs dialogs = new() { ConfirmAnswer = true };
        return HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                var alpha = await services.Notes.CreateWithContentAsync("alpha one", "alpha one", openTab: false, CancellationToken.None);
                await services.Notes.CreateWithContentAsync("beta two", "beta two", openTab: false, CancellationToken.None);
                await viewModel.CloseTabCommand.ExecuteAsync(null);
                Assert.Empty(viewModel.OpenTabs);

                viewModel.SearchTerm = "alpha";
                await HeadlessShell.SettleUntilAsync(() => Titles(viewModel).SequenceEqual(["alpha one"]));
                var notesBefore = await services.Notes.CountNotesAsync(null, CancellationToken.None);

                await viewModel.DeleteNoteAsync(alpha.Id);

                Assert.Empty(viewModel.OpenTabs);
                Assert.Equal(notesBefore - 1, await services.Notes.CountNotesAsync(null, CancellationToken.None));
            },
            dialogs);
    }

    [Fact]
    public Task NewNote_InSelectedFolder_LandsThereAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(services, "Work");
            await SelectFolderAsync(viewModel, work);

            await viewModel.NewNoteCommand.ExecuteAsync(null);

            var created = viewModel.SelectedTab;
            Assert.NotNull(created);
            Assert.Equal(work, (await services.NoteRows.GetAsync(created.Id, CancellationToken.None))?.FolderId);
            Assert.Equal([created], viewModel.VisibleTabs);
            await HeadlessShell.SettleUntilAsync(() => viewModel.Notes.Any(row => row.Id == created.Id));
        });

    [Fact]
    public Task DailyNote_WithFolderSelected_StaysUnfiledAndSwitchesToUnfiledAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(services, "Work");
            await SelectFolderAsync(viewModel, work);
            var today = DailyNoteNames.TitleFor(DateOnly.FromDateTime(DateTime.Now));

            await viewModel.OpenDailyNoteCommand.ExecuteAsync(null);
            await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab?.Title == today);

            var daily = await services.NoteRows.GetAsync(viewModel.SelectedTab!.Id, CancellationToken.None);
            Assert.NotNull(daily);
            Assert.Null(daily.FolderId);
            Assert.Equal(NoteListScope.Unfiled, viewModel.Folders.Scope);
            Assert.Contains(viewModel.SelectedTab, viewModel.VisibleTabs);
        });

    [Fact]
    public Task QuickSwitcher_FindsNotesInAllFoldersAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var work = await CreateFolderAsync(services, "Work");
            await SaveNoteAsync(services, work, "zebra in a folder");
            viewModel.Folders.Selected = viewModel.Folders.Items.Single(item => item.Kind == NoteListScopeKind.Unfiled);
            await HeadlessShell.SettleUntilAsync(() => !Titles(viewModel).Contains("zebra in a folder"));

            await viewModel.Switcher.ShowAsync();
            viewModel.Switcher.Query = "zebra";

            await HeadlessShell.SettleUntilAsync(() => viewModel.Switcher.Results.Any(row => row.Title == "zebra in a folder"));
            viewModel.Switcher.CloseCommand.Execute(null);
        });

    [Fact]
    public Task Scope_PersistsAcrossRestartAsync() =>
        RunTwoSessionsAsync(
            async (viewModel, services) =>
            {
                var work = await CreateFolderAsync(services, "Work");
                await SelectFolderAsync(viewModel, work);
                await WaitForStoredScopeAsync(services, work);
                return work;
            },
            (viewModel, work) =>
            {
                Assert.Equal(NoteListScope.InFolder(work), viewModel.Folders.Scope);
                return Task.CompletedTask;
            });

    [Fact]
    public Task DeletedPersistedFolder_FallsBackToAllAsync() =>
        RunTwoSessionsAsync(
            async (_, services) =>
            {
                // What a session leaves behind when its folder is deleted by another copy before the next start.
                var gone = Guid.NewGuid();
                await services.AppMeta.SetAsync(
                    AppConstants.META_KEY_NOTE_LIST_SCOPE,
                    $"{{\"Kind\":{(int)NoteListScopeKind.Folder},\"FolderId\":\"{gone:D}\"}}",
                    CancellationToken.None);
                return gone;
            },
            (viewModel, _) =>
            {
                Assert.Equal(NoteListScope.All, viewModel.Folders.Scope);
                Assert.Equal(NoteListScopeKind.All, viewModel.Folders.Selected?.Kind);
                return Task.CompletedTask;
            });

    /// <summary>
    /// The board rebuilt from rows read before an open tab's newest title reached the store keeps the tab's title.
    /// This is the race behind the flaky Ctrl+N test: the refresh at the end of New Note used to put "Untitled" back
    /// over a title typed meanwhile, and nothing renamed the row again.
    /// </summary>
    [Fact]
    public Task NoteListRefresh_TakesTitlesFromOpenTabsAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var first = viewModel.SelectedTab;
            Assert.NotNull(first);
            var stored = await services.NoteRows.GetTitleAsync(first.Id, CancellationToken.None);

            // Newer than the row: what a title typed after the refresh's query looks like to that refresh.
            first.Title = "typed after the query";
            Assert.NotEqual(stored, first.Title);

            await viewModel.NewNoteCommand.ExecuteAsync(null);

            var row = viewModel.Notes.Single(note => note.Id == first.Id);
            Assert.Equal("typed after the query", row.Title);
        });

    private static async Task<Guid> CreateFolderAsync(AppServices services, string name)
    {
        var result = await services.NoteFolders.CreateAsync(name, CancellationToken.None);
        Assert.NotNull(result.Folder);
        return result.Folder.Id;
    }

    private static async Task SaveNoteAsync(AppServices services, Guid? folderId, string content)
    {
        var note = await services.Notes.CreateInFolderAsync(folderId, CancellationToken.None);
        await services.Notes.SaveContentAsync(note.Id, content, 0, note.UpdatedUtc, CancellationToken.None);
    }

    /// <summary>Waits for the folder list to show the folder (it reloads on its own after a create), then picks it.</summary>
    private static async Task SelectFolderAsync(MainWindowViewModel viewModel, Guid folderId)
    {
        await HeadlessShell.SettleUntilAsync(() => viewModel.Folders.Items.Any(item => item.FolderId == folderId));
        viewModel.Folders.Selected = viewModel.Folders.Items.Single(item => item.FolderId == folderId);
        Assert.Equal(NoteListScope.InFolder(folderId), viewModel.Folders.Scope);
    }

    private static List<string> Titles(MainWindowViewModel viewModel) => viewModel.Notes.Select(row => row.Title).ToList();

    private static async Task WaitForStoredScopeAsync(AppServices services, Guid folderId)
    {
        for (var attempt = 0; attempt < TARGET_POLL_ATTEMPTS; attempt++)
        {
            var stored = await services.AppMeta.GetAsync(AppConstants.META_KEY_NOTE_LIST_SCOPE, CancellationToken.None);
            if (stored != null && stored.Contains(folderId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            await HeadlessShell.PumpAsync(TARGET_POLL_MS);
        }

        Assert.Fail("The note list scope was not stored.");
    }

    /// <summary>Two shell sessions over one data folder: the first leaves something behind, the second starts on it.</summary>
    private static Task RunTwoSessionsAsync(
        Func<MainWindowViewModel, AppServices, Task<Guid>> first,
        Func<MainWindowViewModel, Guid, Task> second) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var carried = await RunSessionAsync((viewModel, services) => first(viewModel, services));
                await RunSessionAsync(async (viewModel, _) =>
                {
                    await second(viewModel, carried);
                    return carried;
                });
                return true;
            },
            CancellationToken.None);

    private static async Task<Guid> RunSessionAsync(Func<MainWindowViewModel, AppServices, Task<Guid>> body)
    {
        var (window, viewModel, services) = await HeadlessShell.StartAsync();
        try
        {
            await HeadlessShell.SettleUntilAsync(() => viewModel.OpenTabs.Count >= 1);
            return await body(viewModel, services);
        }
        finally
        {
            await viewModel.ShutdownAsync();
            window.Close();
            services.Dispose();
        }
    }

    private static async Task<QuickCaptureTarget?> ReadTargetAsync(AppServices services) =>
        (await services.AppMeta.GetJsonAsync<NotesPreferences>(AppConstants.META_KEY_NOTES_PREFERENCES, CancellationToken.None))?.CaptureTarget;

    private static string[] ConflictFiles(AppServices services) =>
        Directory.Exists(services.Paths.ConflictsDirectory) ? Directory.GetFiles(services.Paths.ConflictsDirectory) : [];

    private sealed class FailingWriter : INoteWriter
    {
        public Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default) =>
            throw new DataStoreException(DataStoreFailure.Locked, "database is locked (simulated)");

        public Task<JotUndoOutcome> RemoveAppendedAsync(Guid noteId, string appended, CancellationToken cancellationToken = default) =>
            throw new DataStoreException(DataStoreFailure.Locked, "database is locked (simulated)");

        public NoteTabViewModel? FindOpenTab(Guid noteId) => null;
    }

    private sealed class CountingDialogs : IDialogService
    {
        public IDialogService OwnedBy(object viewModel) => this;

        public int ErrorCount { get; private set; }

        public Task<bool> ConfirmAsync(string title, string message, string confirmText = DialogButtons.OK, string cancelText = DialogButtons.CANCEL, bool destructive = false) =>
            Task.FromResult(false);

        public Task ShowErrorAsync(string title, string message, string? details = null)
        {
            ErrorCount++;
            return Task.CompletedTask;
        }

        public Task<string?> PromptTextAsync(string title, string message, string initialValue) => Task.FromResult<string?>(null);

        public Task<SaveChangesResult> AskSaveChangesAsync(string displayName) => Task.FromResult(SaveChangesResult.Cancel);

        public Task<string?> OpenFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<IReadOnlyList<string>> OpenFilesAsync(string title, bool allowMultiple, IReadOnlyList<FilePickerFileType> filters) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> SaveFileAsync(string title, string suggestedFileName, string defaultExtension, IReadOnlyList<FilePickerFileType> filters) =>
            Task.FromResult<string?>(null);
    }
}
