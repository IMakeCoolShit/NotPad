using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.LargeFiles;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The real shell window, driven off-screen by Avalonia's headless platform.</summary>
/// <remarks>
/// <para>
/// Keystrokes go through the same routing as on a desktop — tunnel handlers, KeyBindings, focus —
/// which is where the shortcut and focus bugs live that ViewModel tests cannot see. Nothing here
/// touches the real desktop or takes focus from another application.
/// </para>
/// </remarks>
public sealed class ShellHeadlessTests
{
    private const int SETTLE_STEP_MS = 20;

    private const int SETTLE_LIMIT_MS = 15000;

    /// <summary>Longer than the database watcher's debounce plus one pass, so an outside write has been picked up.</summary>
    private const int WATCHER_PASS_MS = 1200;

    /// <summary>Longer than the side panel's search and the autosave debounces.</summary>
    private const int DEBOUNCE_PASS_MS = 600;

    /// <summary>A few UI passes, for continuations queued by a write to land.</summary>
    private const int SHORT_PUMP_MS = 200;

    /// <summary>Long enough that the next write's <c>updated_utc</c> is later.</summary>
    private const int TIMESTAMP_TICK_MS = 20;

    /// <summary>Just under <see cref="NoteTabViewModel.LARGE_DOCUMENT_CHARS"/>: opens as a normal tab, but slowly.</summary>
    private const int SLOW_OPEN_BODY_CHARS = 4_000_000;

    /// <summary>Enough notes past the first page that "Load more" has a second page.</summary>
    private const int SECOND_PAGE_NOTES = 60;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task Shortcuts_DriveTabsSwitcherAndReopenThroughTheRealWindowAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var (window, viewModel, services) = await StartShellAsync();
                try
                {
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 1);

                    // Ctrl+N twice, typing a recognisable body into the last note.
                    Press(window, PhysicalKey.N, RawInputModifiers.Control);
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 2 && !viewModel.NewNoteCommand.IsRunning);
                    // Wait for the whole command, not just the new tab. Its last step re-reads the note list,
                    // and that query is issued before the typing below is saved. Under load it finished after
                    // the tab's title change had renamed the row in place, rebuilt the rows from the stale
                    // read (back to "Untitled"), and nothing renamed the row again, so the wait for the
                    // "zebra" row below timed out.
                    Press(window, PhysicalKey.N, RawInputModifiers.Control);
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 3 && !viewModel.NewNoteCommand.IsRunning);
                    window.KeyTextInput("zebra crossing notes");
                    Press(window, PhysicalKey.Enter, RawInputModifiers.None);
                    window.KeyTextInput("the stripes are at https://example.com/zebra.");
                    await viewModel.FlushPendingEditsAsync(CancellationToken.None);
                    Assert.Same(viewModel.OpenTabs[2], viewModel.SelectedTab);
                    await SettleUntilAsync(() => viewModel.OpenTabs[2].Title == "zebra crossing notes");
                    await SettleUntilAsync(() => viewModel.Notes.Any(row => row.Title == "zebra crossing notes"));

                    // Ctrl+Tab wraps from the last tab to the first; Ctrl+Shift+Tab goes back; Ctrl+9 is the last.
                    Press(window, PhysicalKey.Tab, RawInputModifiers.Control);
                    await SettleUntilAsync(() => viewModel.SelectedTab == viewModel.OpenTabs[0]);
                    Press(window, PhysicalKey.Tab, RawInputModifiers.Control | RawInputModifiers.Shift);
                    await SettleUntilAsync(() => viewModel.SelectedTab == viewModel.OpenTabs[2]);
                    Press(window, PhysicalKey.Digit1, RawInputModifiers.Control);
                    await SettleUntilAsync(() => viewModel.SelectedTab == viewModel.OpenTabs[0]);
                    Press(window, PhysicalKey.Digit9, RawInputModifiers.Control);
                    await SettleUntilAsync(() => viewModel.SelectedTab == viewModel.OpenTabs[2]);
                    var zebraId = viewModel.OpenTabs[2].Id;

                    // Ctrl+P from the editor: the query box gets focus, typing searches body text, Enter opens.
                    Press(window, PhysicalKey.Digit1, RawInputModifiers.Control);
                    await SettleUntilAsync(() => viewModel.SelectedTab == viewModel.OpenTabs[0]);
                    Press(window, PhysicalKey.P, RawInputModifiers.Control);
                    await SettleUntilAsync(() => viewModel.Switcher.IsOpen && IsFocused(window, nameof(MainWindow.SwitcherQueryBox)));
                    window.KeyTextInput("stripes");
                    await SettleUntilAsync(() => viewModel.Switcher.Query == "stripes");
                    await SettleUntilAsync(() => viewModel.Switcher.Results.Count == 1);
                    SaveFrame(window, "shell-switcher.png");
                    Press(window, PhysicalKey.Enter, RawInputModifiers.None);
                    await SettleUntilAsync(() => !viewModel.Switcher.IsOpen && viewModel.SelectedTab?.Id == zebraId);

                    // Escape from the menu-opened switcher returns focus to the editor, not the hidden box;
                    // window shortcuts pressed while it is open leave the tabs behind it alone.
                    viewModel.ShowQuickSwitcherCommand.Execute(null);
                    await SettleUntilAsync(() => IsFocused(window, nameof(MainWindow.SwitcherQueryBox)));
                    Press(window, PhysicalKey.W, RawInputModifiers.Control);
                    Press(window, PhysicalKey.N, RawInputModifiers.Control);
                    await Task.Delay(200);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(3, viewModel.OpenTabs.Count);
                    Assert.True(viewModel.Switcher.IsOpen);
                    Assert.True(IsFocused(window, nameof(MainWindow.SwitcherQueryBox)));
                    Press(window, PhysicalKey.Escape, RawInputModifiers.None);
                    await SettleUntilAsync(() => !viewModel.Switcher.IsOpen && !IsFocused(window, nameof(MainWindow.SwitcherQueryBox)));

                    // Ctrl+W then Ctrl+Shift+T brings the same note back.
                    Press(window, PhysicalKey.W, RawInputModifiers.Control);
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 2);
                    Press(window, PhysicalKey.T, RawInputModifiers.Control | RawInputModifiers.Shift);
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 3 && viewModel.SelectedTab?.Id == zebraId);

                    SaveFrame(window, "shell-after-shortcuts.png");
                }
                finally
                {
                    await viewModel.ShutdownAsync();
                    window.Close();
                    services.Dispose();
                }

                // Dispatch has no Func<Task> overload; returning a value keeps the whole body awaited.
                return true;
            },
            CancellationToken.None);

    /// <summary>A rename by another writer reaches the open tab and is never replaced by the first line.</summary>
    [Fact]
    public Task ExternalRename_OfAnOpenNote_IsShownInTheTabAndSurvivesTypingAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var (window, viewModel, services) = await StartShellAsync();
                try
                {
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 1 && viewModel.SelectedTab != null);
                    var tab = viewModel.SelectedTab!;

                    // What another copy of the app does on a rename: same database, another writer.
                    await services.Notes.RenameAsync(tab.Id, "Sprint plan", CancellationToken.None);
                    await SettleUntilAsync(() => viewModel.Notes.Any(row => row.Id == tab.Id && row.Title == "Sprint plan"));
                    await SettleUntilAsync(() => tab.Title == "Sprint plan");

                    ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "Goals for Q4");
                    await viewModel.FlushPendingEditsAsync(CancellationToken.None);
                    await PumpAsync(SHORT_PUMP_MS);

                    var stored = await services.NoteRows.GetAsync(tab.Id, CancellationToken.None);
                    Assert.NotNull(stored);
                    Assert.Equal("Sprint plan", stored.Title);
                    Assert.Equal("Sprint plan", tab.Title);
                }
                finally
                {
                    await viewModel.ShutdownAsync();
                    window.Close();
                    services.Dispose();
                }

                return true;
            },
            CancellationToken.None);

    /// <summary>A first-line edit updates its row in place instead of rebuilding the board from page 0.</summary>
    [Fact]
    public Task FirstLineEdit_WithLoadMorePagesShown_UpdatesTheRowInPlaceAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var (window, viewModel, services) = await StartShellAsync();
                try
                {
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 1 && viewModel.SelectedTab != null);
                    var bulkCount = AppConstants.NOTE_LIST_PAGE_SIZE + SECOND_PAGE_NOTES;
                    for (var index = 0; index < bulkCount; index++)
                    {
                        var bulk = await services.Notes.CreateAsync($"bulk {index}", cancellationToken: CancellationToken.None);
                        await services.Notes.CloseTabAsync(bulk.Id, CancellationToken.None);
                    }

                    await SettleUntilAsync(() => viewModel.TotalNoteCount == bulkCount + 1);
                    await PumpAsync(WATCHER_PASS_MS);
                    await viewModel.LoadMoreNotesCommand.ExecuteAsync(null);
                    Assert.Equal(bulkCount + 1, viewModel.Notes.Count);

                    var tab = viewModel.SelectedTab!;
                    ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "Weekly review");
                    await viewModel.FlushPendingEditsAsync(CancellationToken.None);
                    await PumpAsync(DEBOUNCE_PASS_MS);

                    Assert.Equal(bulkCount + 1, viewModel.Notes.Count);
                    Assert.Contains(viewModel.Notes, row => row.Id == tab.Id && row.Title == "Weekly review");
                }
                finally
                {
                    await viewModel.ShutdownAsync();
                    window.Close();
                    services.Dispose();
                }

                return true;
            },
            CancellationToken.None);

    /// <summary>Keys typed straight after Enter in Ctrl+P never land in the previously active note.</summary>
    [Fact]
    public Task TypeAheadAfterSwitcherEnter_NeverLandsInThePreviousNoteAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var (window, viewModel, services) = await StartShellAsync();
                try
                {
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 1 && viewModel.SelectedTab != null);
                    var alpha = viewModel.SelectedTab!;
                    ((InMemoryDocument)alpha.EditorDocument).InsertText(0, 0, "alpha body");
                    await viewModel.FlushPendingEditsAsync(CancellationToken.None);

                    // A closed note with a body large enough that opening it takes a while.
                    var bravo = await services.Notes.CreateAsync("Bravo", cancellationToken: CancellationToken.None);
                    await services.Notes.SaveContentAsync(bravo.Id, "Bravo\n" + new string('x', SLOW_OPEN_BODY_CHARS), 0, CancellationToken.None);
                    await services.Notes.CloseTabAsync(bravo.Id, CancellationToken.None);
                    await PumpAsync(WATCHER_PASS_MS);

                    Press(window, PhysicalKey.P, RawInputModifiers.Control);
                    await SettleUntilAsync(() => viewModel.Switcher.IsOpen && IsFocused(window, nameof(MainWindow.SwitcherQueryBox)));
                    window.KeyTextInput("Bravo");
                    await SettleUntilAsync(() => viewModel.Switcher.SelectedResult?.Id == bravo.Id);
                    await PumpAsync(DEBOUNCE_PASS_MS);

                    Press(window, PhysicalKey.Enter, RawInputModifiers.None);
                    Dispatcher.UIThread.RunJobs(DispatcherPriority.Input);
                    window.KeyTextInput("zz");
                    Dispatcher.UIThread.RunJobs();

                    await SettleUntilAsync(() => viewModel.SelectedTab?.Id == bravo.Id && !viewModel.Switcher.IsOpen);
                    await PumpAsync(SHORT_PUMP_MS);
                    Assert.DoesNotContain("zz", alpha.GetContentForSave(), StringComparison.Ordinal);
                }
                finally
                {
                    await viewModel.ShutdownAsync();
                    window.Close();
                    services.Dispose();
                }

                return true;
            },
            CancellationToken.None);

    /// <summary>A first line rewritten outside the app (by another copy of the app) leaves the title automatic.</summary>
    [Fact]
    public Task FirstLineChangedOutsideTheApp_TitleKeepsFollowingAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using (NoteTabViewModel first = CreateTab(note, services.Notes, services))
                {
                    ((InMemoryDocument)first.EditorDocument).InsertText(0, 0, "Shopping\nmilk");
                    await first.FlushAsync(CancellationToken.None);
                }

                await services.Notes.SaveContentAsync(note.Id, "Groceries\nmilk\neggs", 0, CancellationToken.None);

                var reloaded = await services.NoteRows.GetAsync(note.Id, CancellationToken.None);
                Assert.NotNull(reloaded);
                Assert.Equal("Groceries", reloaded.Title);

                using NoteTabViewModel second = CreateTab(reloaded, services.Notes, services);
                ((InMemoryDocument)second.EditorDocument).InsertText(0, "Groceries".Length, " for Sunday");
                await second.FlushAsync(CancellationToken.None);

                var stored = await services.NoteRows.GetAsync(note.Id, CancellationToken.None);
                Assert.NotNull(stored);
                Assert.Equal("Groceries for Sunday", stored.Title);
                Assert.Equal("Groceries for Sunday", second.Title);
                return true;
            },
            CancellationToken.None);

    /// <summary>The title rides in the content write, so a failed autosave retries both.</summary>
    [Fact]
    public Task AutosaveFailure_RetriesTitleWithContentAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                HookedNoteService notes = new(services.Notes);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, notes, services);

                var failOnce = true;
                notes.BeforeSave = () =>
                {
                    if (failOnce)
                    {
                        failOnce = false;
                        throw new DataStoreException(DataStoreFailure.Locked, "database is locked (simulated)");
                    }

                    return Task.CompletedTask;
                };

                ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "Hello world");
                await tab.FlushAsync(CancellationToken.None);

                var afterFailure = await services.NoteRows.GetAsync(note.Id, CancellationToken.None);
                Assert.NotNull(afterFailure);
                Assert.Equal(AppConstants.UNTITLED_NOTE_TITLE, tab.Title);
                Assert.Equal(AppConstants.UNTITLED_NOTE_TITLE, afterFailure.Title);

                await tab.FlushAsync(CancellationToken.None);

                var afterRetry = await services.NoteRows.GetAsync(note.Id, CancellationToken.None);
                Assert.NotNull(afterRetry);
                Assert.Equal("Hello world", tab.Title);
                Assert.Equal("Hello world", afterRetry.Title);
                return true;
            },
            CancellationToken.None);

    /// <summary>A foreign write landing just after an autosave is reloaded by the watcher, never overwritten.</summary>
    [Fact]
    public Task ForeignWriteJustAfterAutosave_IsShownNotOverwrittenAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                HookedNoteService notes = new(services.Notes);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, notes, services);

                // What another copy of the app does, right after the tab's save returns. It goes to the real service, not the hook.
                var once = true;
                notes.AfterSave = async id =>
                {
                    if (once)
                    {
                        once = false;
                        await Task.Delay(TIMESTAMP_TICK_MS);
                        await services.Notes.SaveContentAsync(id, "Shopping\nANOTHER COPY: added eggs", 0, CancellationToken.None);
                    }
                };

                ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "Shopping");
                await tab.FlushAsync(CancellationToken.None);
                await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);
                Assert.Contains("ANOTHER COPY", tab.GetContentForSave(), StringComparison.Ordinal);

                ((InMemoryDocument)tab.EditorDocument).InsertText(0, "Shopping".Length, " list");
                await tab.FlushAsync(CancellationToken.None);

                var stored = await services.NoteRows.GetAsync(note.Id, CancellationToken.None);
                Assert.NotNull(stored);
                Assert.Contains("ANOTHER COPY", stored.Content, StringComparison.Ordinal);
                return true;
            },
            CancellationToken.None);

    /// <summary>A watcher pass whose text is unchanged (a language change elsewhere) keeps undo history.</summary>
    [Fact]
    public Task WatcherReload_SameText_KeepsUndoHistoryAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, services.Notes, services);
                var blocked = 0;
                tab.AutosaveBlocked += (_, _) => blocked++;

                var document = (InMemoryDocument)tab.EditorDocument;
                document.InsertText(0, 0, "undo me");
                await tab.FlushAsync(CancellationToken.None);
                Assert.True(document.CanUndo);

                await Task.Delay(TIMESTAMP_TICK_MS);
                await services.Notes.SetLanguageAsync(note.Id, "python", CancellationToken.None);
                await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

                Assert.True(document.CanUndo, "a reload with identical text must not clear undo");

                // The newer timestamp was adopted, so the next autosave is not reported as a conflict.
                document.InsertText(0, "undo me".Length, " please");
                await tab.FlushAsync(CancellationToken.None);
                Assert.Equal(0, blocked);
                return true;
            },
            CancellationToken.None);

    /// <summary>Another copy of the app sets a line function only: the watcher pass shows it, and the next edit keeps it.</summary>
    [Fact]
    public Task ExternalFunctionChange_ReloadsIntoTheOpenTabAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, services.Notes, services);
                var blocked = 0;
                tab.AutosaveBlocked += (_, _) => blocked++;

                var document = (InMemoryDocument)tab.EditorDocument;
                document.InsertText(0, 0, "call bank");
                await tab.FlushAsync(CancellationToken.None);

                await Task.Delay(TIMESTAMP_TICK_MS);
                var stored = await services.NoteRows.GetAsync(note.Id, CancellationToken.None);
                var encoded = LineFunctionCodec.Encode(["call bank"], [LineFunction.ToDo]);
                await services.Notes.SaveContentAsync(note.Id, "call bank", 0, stored!.UpdatedUtc, encoded, CancellationToken.None);
                await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

                Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(0));
                Assert.Equal("call bank", tab.GetContentForSave());

                document.InsertText(0, "call bank".Length, " today");
                await tab.FlushAsync(CancellationToken.None);

                Assert.Equal(0, blocked);
                var after = await services.NoteRows.GetAsync(note.Id, CancellationToken.None);
                Assert.Equal("call bank today", after?.Content);
                Assert.Equal([LineFunction.ToDo], LineFunctionCodec.Decode(after?.LineFunctions, ["call bank today"], out _));
                return true;
            },
            CancellationToken.None);

    /// <summary>
    /// Two copies rebuild the same stale functions after a writer that knows nothing about them: the one whose functions-only
    /// write loses reloads the winner's row, with no conflict file and no warning.
    /// </summary>
    [Fact]
    public Task FunctionRepairLosesTheRace_ReloadsWithNoConflictAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                HookedNoteService notes = new(services.Notes);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, notes, services);
                var blocked = 0;
                tab.AutosaveBlocked += (_, _) => blocked++;

                var document = (InMemoryDocument)tab.EditorDocument;
                document.InsertText(0, 0, "milk\neggs");
                await tab.FlushAsync(CancellationToken.None);
                Assert.True(tab.TrySetLineFunction(0, "milk", LineFunction.None, LineFunction.ToDo));
                await tab.FlushAsync(CancellationToken.None);

                // A writer that keeps the stored functions adds a line on top: the stored value is now stale.
                await Task.Delay(TIMESTAMP_TICK_MS);
                var stored = await services.NoteRows.GetAsync(note.Id, CancellationToken.None);
                var changed = await services.Notes.SaveContentAsync(note.Id, "bread\nmilk\neggs", 0, stored!.UpdatedUtc, CancellationToken.None);

                // The other copy's repair lands just before this tab's.
                var once = true;
                notes.BeforeSave = async () =>
                {
                    if (once)
                    {
                        once = false;
                        await Task.Delay(TIMESTAMP_TICK_MS);
                        var theirs = LineFunctionCodec.Encode(["bread", "milk", "eggs"], [LineFunction.Comment, LineFunction.ToDo, LineFunction.None]);
                        await services.Notes.TrySaveLineFunctionsAsync(note.Id, "bread\nmilk\neggs", theirs, changed.UpdatedUtc, CancellationToken.None);
                    }
                };

                await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

                Assert.Equal("bread\nmilk\neggs", tab.GetContentForSave());
                Assert.Equal(LineFunction.Comment, tab.GetLineFunction(0));
                Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(1));
                Assert.False(tab.HasPendingEdits);
                Assert.Equal(0, blocked);
                var conflicts = services.Paths.ConflictsDirectory;
                Assert.False(Directory.Exists(conflicts) && Directory.EnumerateFiles(conflicts).Any());
                return true;
            },
            CancellationToken.None);

    /// <summary>"Load more" after an edit moved an old note to the top never shows it twice, and outside edits keep arriving.</summary>
    [Fact]
    public Task LoadMore_AfterAnEditMovedANoteUp_ShowsNoDuplicateAndExternalEditsStillArriveAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var (window, viewModel, services) = await StartShellAsync();
                try
                {
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 1 && viewModel.SelectedTab != null);
                    var bulkCount = AppConstants.NOTE_LIST_PAGE_SIZE + SECOND_PAGE_NOTES;
                    var oldest = Guid.Empty;
                    for (var index = 0; index < bulkCount; index++)
                    {
                        var bulk = await services.Notes.CreateAsync($"bulk {index}", cancellationToken: CancellationToken.None);
                        await services.Notes.CloseTabAsync(bulk.Id, CancellationToken.None);
                        if (index == 0)
                        {
                            oldest = bulk.Id;
                        }
                    }

                    await SettleUntilAsync(() => viewModel.TotalNoteCount == bulkCount + 1);
                    await PumpAsync(WATCHER_PASS_MS);

                    // Opened from beyond the first page and edited, then "Load more" before the watcher's pass.
                    await viewModel.OpenNoteAsync(oldest);
                    var tab = viewModel.OpenTabs.Single(open => open.Id == oldest);
                    ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "Edited from switcher");
                    await tab.FlushAsync(CancellationToken.None);
                    await viewModel.LoadMoreNotesCommand.ExecuteAsync(null);
                    Assert.Equal(viewModel.Notes.Count, viewModel.Notes.Select(row => row.Id).Distinct().Count());

                    await PumpAsync(WATCHER_PASS_MS);

                    // What another copy of the app does to the open note.
                    await services.Notes.SaveContentAsync(oldest, "ANOTHER COPY rewrote this", 0, CancellationToken.None);
                    await SettleUntilAsync(() => tab.GetContentForSave() == "ANOTHER COPY rewrote this");
                }
                finally
                {
                    await viewModel.ShutdownAsync();
                    window.Close();
                    services.Dispose();
                }

                return true;
            },
            CancellationToken.None);

    /// <summary>A "Load more" page that arrives after the search changed is dropped, not appended to the new results.</summary>
    [Fact]
    public Task LoadMore_PageArrivingAfterASearchChange_IsDroppedAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                HookedNoteService? notes = null;
                var (window, viewModel, services) = await StartShellAsync(inner => notes = new HookedNoteService(inner));
                try
                {
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 1 && viewModel.SelectedTab != null);
                    var bulkCount = AppConstants.NOTE_LIST_PAGE_SIZE + SECOND_PAGE_NOTES;
                    for (var index = 0; index < bulkCount; index++)
                    {
                        var bulk = await services.Notes.CreateAsync($"bulk {index}", cancellationToken: CancellationToken.None);
                        await services.Notes.CloseTabAsync(bulk.Id, CancellationToken.None);
                    }

                    await SettleUntilAsync(() => viewModel.TotalNoteCount == bulkCount + 1);

                    // The second page is held back until the board shows the new search's results.
                    TaskCompletionSource secondPage = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    notes!.BeforeSearchPage = offset => offset > 0 ? secondPage.Task : Task.CompletedTask;
                    var loadMore = viewModel.LoadMoreNotesCommand.ExecuteAsync(null);
                    viewModel.SearchTerm = "bulk 0";
                    await SettleUntilAsync(() => viewModel.TotalNoteCount == 1 && viewModel.Notes.Count == 1);

                    secondPage.SetResult();
                    await loadMore;

                    Assert.Equal("bulk 0", Assert.Single(viewModel.Notes).Title);
                    notes.BeforeSearchPage = null;
                }
                finally
                {
                    await viewModel.ShutdownAsync();
                    window.Close();
                    services.Dispose();
                }

                return true;
            },
            CancellationToken.None);

    /// <summary>A final flush the database refuses leaves the buffer in the conflicts folder, not nowhere.</summary>
    [Fact]
    public Task UnsavedCopy_FlushRefusedAtShutdown_WritesTheBufferToAFileAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                HookedNoteService notes = new(services.Notes)
                {
                    BeforeSave = () => throw new DataStoreException(DataStoreFailure.Locked, "database is locked (simulated)"),
                };
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, notes, services);
                Assert.Null(await tab.SaveUnsavedCopyIfPendingAsync(CancellationToken.None));

                ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "typed just before closing");
                await tab.FlushAsync(CancellationToken.None);
                var copyPath = await tab.SaveUnsavedCopyIfPendingAsync(CancellationToken.None);

                Assert.NotNull(copyPath);
                Assert.Equal("typed just before closing", await File.ReadAllTextAsync(copyPath, CancellationToken.None));
                return true;
            },
            CancellationToken.None);

    /// <summary>
    /// Closing a tab whose last save the database refused keeps the typing: in the conflicts folder, or, when even that
    /// cannot be written, in the tab, which stays open.
    /// </summary>
    [Fact]
    public Task CloseTab_SaveRefused_KeepsTheTypingAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                HookedNoteService? notes = null;
                var (window, viewModel, services) = await StartShellAsync(inner => notes = new HookedNoteService(inner));
                try
                {
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 1 && viewModel.SelectedTab != null);
                    var tab = viewModel.SelectedTab!;
                    notes!.BeforeSave = () => throw new DataStoreException(DataStoreFailure.Locked, "database is locked (simulated)");
                    ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "typed while locked");

                    // The conflicts folder cannot be created: the tab stays open with its text.
                    var conflicts = services.Paths.ConflictsDirectory;
                    if (Directory.Exists(conflicts))
                    {
                        Directory.Delete(conflicts, recursive: true);
                    }

                    await File.WriteAllTextAsync(conflicts, string.Empty, CancellationToken.None);
                    await viewModel.CloseTabCommand.ExecuteAsync(null);
                    Assert.Contains(tab, viewModel.OpenTabs);
                    Assert.Equal("typed while locked", tab.GetContentForSave());
                    Assert.Contains("kept open", viewModel.StatusBar.WarningText, StringComparison.Ordinal);

                    File.Delete(conflicts);
                    await viewModel.CloseTabCommand.ExecuteAsync(null);
                    Assert.DoesNotContain(tab, viewModel.OpenTabs);
                    var copy = Assert.Single(Directory.EnumerateFiles(conflicts));
                    Assert.Equal("typed while locked", await File.ReadAllTextAsync(copy, CancellationToken.None));
                    notes.BeforeSave = null;
                }
                finally
                {
                    await viewModel.ShutdownAsync();
                    window.Close();
                    services.Dispose();
                }

                return true;
            },
            CancellationToken.None);

    /// <summary>
    /// After a lost save whose conflict file could not be written, the tab keeps the only copy of its text: a later outside
    /// write does not replace it, and the unsaved copy still writes it out.
    /// </summary>
    [Fact]
    public Task AutosaveConflict_NoConflictFile_KeepsTheTabsTextAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, services.Notes, services);

                var document = (InMemoryDocument)tab.EditorDocument;
                document.InsertText(0, 0, "mine");
                await tab.FlushAsync(CancellationToken.None);
                await services.Notes.SaveContentAsync(note.Id, "theirs", 0, CancellationToken.None);
                var conflicts = services.Paths.ConflictsDirectory;
                if (Directory.Exists(conflicts))
                {
                    Directory.Delete(conflicts, recursive: true);
                }

                await File.WriteAllTextAsync(conflicts, string.Empty, CancellationToken.None);
                document.InsertText(0, "mine".Length, " more");
                await tab.FlushAsync(CancellationToken.None);
                Assert.True(tab.HoldsUnsavedText);

                await Task.Delay(TIMESTAMP_TICK_MS);
                await services.Notes.SaveContentAsync(note.Id, "a third write", 0, CancellationToken.None);
                await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);
                Assert.Equal("mine more", tab.GetContentForSave());

                File.Delete(conflicts);
                var copyPath = await tab.SaveUnsavedCopyIfPendingAsync(CancellationToken.None);
                Assert.NotNull(copyPath);
                Assert.Equal("mine more", await File.ReadAllTextAsync(copyPath, CancellationToken.None));
                return true;
            },
            CancellationToken.None);

    /// <summary>A file dropped onto an empty note, then typed into, saves with no false "changed by another copy".</summary>
    [Fact]
    public Task DropFileOntoEmptyNote_ThenType_SavesWithoutAConflictAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var path = Path.Combine(Path.GetTempPath(), "notpad-drop-" + Guid.NewGuid().ToString("N") + ".py");
            await File.WriteAllTextAsync(path, "print(1)", CancellationToken.None);
            try
            {
                var tab = viewModel.SelectedTab!;
                List<string> messages = [];
                tab.AutosaveBlocked += (_, message) => messages.Add(message);

                await viewModel.OpenFileIntoSelectedTabAsync(path);
                Assert.Same(tab, viewModel.SelectedTab);
                Assert.Equal("python", tab.LanguageId);

                ((InMemoryDocument)tab.EditorDocument).InsertText(0, "print(1)".Length, "\nprint(2)");
                await tab.FlushAsync(CancellationToken.None);

                Assert.Empty(messages);
                Assert.Equal("print(1)\nprint(2)", (await services.NoteRows.GetAsync(tab.Id, CancellationToken.None))?.Content);
            }
            finally
            {
                File.Delete(path);
            }
        });

    /// <summary>Text typed while a slow file save runs is not in the file, so the tab still has unsaved changes.</summary>
    [Fact]
    public Task MarkFileSaved_TypedDuringTheWrite_StaysUnsavedAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, services.Notes, services);
                var document = (InMemoryDocument)tab.EditorDocument;
                document.InsertText(0, 0, "written");
                var path = Path.Combine(environment.RootDirectory, "slow.txt");
                await services.Notes.SaveToFileAsync(note.Id, path, tab.GetContentForSave(), Encoding.UTF8, CancellationToken.None);

                var writtenContentHash = tab.ComputeContentHash();
                document.InsertText(0, "written".Length, " and typed meanwhile");
                await tab.MarkFileSavedAsync(path, Encoding.UTF8, writtenContentHash, CancellationToken.None);

                Assert.True(tab.HasUnsavedFileChanges);
                Assert.True(tab.IsFileDirty);
                return true;
            },
            CancellationToken.None);

    /// <summary>A write stamped earlier than the tab's own (another writer's clock stepped back) is still shown.</summary>
    [Fact]
    public Task WatcherReload_EarlierTimestampFromAnotherWriter_IsStillShownAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, services.Notes, services);

                ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "mine");
                await tab.FlushAsync(CancellationToken.None);

                await services.NoteRows.UpdateContentAsync(
                    note.Id, "theirs", LineFunctionsWrite.Keep, 0, "theirs", expectedUpdatedUtc: default, DateTime.UtcNow.AddDays(-1), NoteSnapshotRequest.None, CancellationToken.None);
                await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

                Assert.Equal("theirs", tab.GetContentForSave());
                return true;
            },
            CancellationToken.None);

    /// <summary>A watcher read that straddles the tab's own conflicting save never replaces the buffer that save kept.</summary>
    [Fact]
    public Task WatcherReload_TabSavedDuringTheRead_KeepsTheBufferAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                HookedNoteRepository rows = new(services.NoteRows);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using NoteTabViewModel tab = new(note, services.Notes, rows, services.Languages, services.Dialogs, NullLogSink.Instance);

                var document = (InMemoryDocument)tab.EditorDocument;
                document.InsertText(0, 0, "mine");
                await tab.FlushAsync(CancellationToken.None);
                await services.Notes.SaveContentAsync(note.Id, "theirs", 0, CancellationToken.None);

                // While the watcher reads the foreign row, the user types and a flush runs, conflicts and leaves the
                // tab clean.
                rows.BeforeGet = async () =>
                {
                    rows.BeforeGet = null;
                    document.InsertText(0, "mine".Length, " more");
                    await tab.FlushAsync(CancellationToken.None);
                };
                await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);

                Assert.Equal("mine more", tab.GetContentForSave());
                return true;
            },
            CancellationToken.None);

    /// <summary>A conflict whose file cannot be written says so, rather than calling the note deleted.</summary>
    [Fact]
    public Task AutosaveConflict_ConflictsFolderUnwritable_SaysSoAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync(cancellationToken: CancellationToken.None);
                using var tab = CreateTab(note, services.Notes, services);
                List<string> messages = [];
                tab.AutosaveBlocked += (_, message) => messages.Add(message);

                var document = (InMemoryDocument)tab.EditorDocument;
                document.InsertText(0, 0, "mine");
                await tab.FlushAsync(CancellationToken.None);
                await services.Notes.SaveContentAsync(note.Id, "theirs", 0, CancellationToken.None);

                Directory.Delete(services.Paths.ConflictsDirectory, recursive: true);
                await File.WriteAllTextAsync(services.Paths.ConflictsDirectory, string.Empty, CancellationToken.None);

                document.InsertText(0, "mine".Length, " more");
                await tab.FlushAsync(CancellationToken.None);

                var message = Assert.Single(messages);
                Assert.Contains("could not be written", message, StringComparison.Ordinal);
                Assert.DoesNotContain("deleted", message, StringComparison.Ordinal);
                return true;
            },
            CancellationToken.None);

    private static NoteTabViewModel CreateTab(Note note, INoteService notes, AppServices services) =>
        new(note, notes, services.NoteRows, services.Languages, services.Dialogs, NullLogSink.Instance);

    /// <param name="wrapNotes">Wraps the shell's note service (to inject a failure); null keeps the real one.</param>
    private static async Task<(MainWindow Window, MainWindowViewModel ViewModel, AppServices Services)> StartShellAsync(
        Func<INoteService, INoteService>? wrapNotes = null)
    {
        AppServices services = new();
        await services.InitializeAsync(CancellationToken.None);

        MainWindow window = new() { Width = 1100, Height = 700 };
        services.MainWindow = window;

        StatusBarViewModel statusBar = new();
        CaptureOptionsViewModel captureOptions = new(services.Capture, services.AppMeta, services.Dialogs, services.Log);
        AttachmentsPanelViewModel attachments = new(
            services.Attachments,
            services.Capture,
            services.Thumbnails,
            services.Clipboard,
            services.Shell,
            services.FileStore,
            services.Paths,
            services.Mp4Exporter,
            captureOptions,
            statusBar,
            services.Dialogs,
            services.Log);
        QuickNotesPanelViewModel quickNotes = new(services.QuickNoteRows, services.Dialogs, services.Log);

        MainWindowViewModel viewModel = new(
            wrapNotes?.Invoke(services.Notes) ?? services.Notes,
            services.NoteRows,
            services.NoteFolders,
            services.AttachmentRows,
            services.AppMeta,
            services.Languages,
            services.FileStore,
            services.Codec,
            services.Thumbnails,
            services.Attachments,
            services.RecordingEdits,
            attachments,
            quickNotes,
            statusBar,
            captureOptions,
            services.Paths,
            services.Shell,
            services.Clipboard,
            services.Dialogs,
            services.Log);

        window.DataContext = viewModel;
        window.Show();
        await viewModel.InitializeAsync(null);
        return (window, viewModel, services);
    }

    private static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers)
    {
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    private static bool IsFocused(Window window, string name) =>
        window.FocusManager?.GetFocusedElement() is Control { Name: { } focused } && focused == name;

    /// <summary>Pumps the UI thread until <paramref name="condition"/> holds; database work completes on the pool.</summary>
    private static async Task SettleUntilAsync(Func<bool> condition)
    {
        for (var waited = 0; waited < SETTLE_LIMIT_MS; waited += SETTLE_STEP_MS)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            await Task.Delay(SETTLE_STEP_MS);
        }

        Assert.True(condition(), "The shell did not reach the expected state in time.");
    }

    /// <summary>Pumps the UI thread for <paramref name="milliseconds"/>, letting debounces and the watcher run.</summary>
    private static async Task PumpAsync(int milliseconds)
    {
        for (var waited = 0; waited < milliseconds; waited += SETTLE_STEP_MS)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(SETTLE_STEP_MS);
        }

        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Writes a rendered frame next to the test binaries, for a human to look at.</summary>
    private static void SaveFrame(Window window, string fileName)
    {
        using var frame = window.CaptureRenderedFrame();
        frame?.Save(Path.Combine(AppContext.BaseDirectory, fileName), PngBitmapEncoderOptions.Default);
    }

    /// <summary>The real repository with hooks before the full-row read the watcher makes and the tab-folder read.</summary>
    internal sealed class HookedNoteRepository(INoteRepository inner) : INoteRepository
    {
        public Func<Task>? BeforeGet { get; set; }

        public async Task<Note?> GetAsync(Guid id, CancellationToken cancellationToken = default)
        {
            if (BeforeGet != null)
            {
                await BeforeGet();
            }

            return await inner.GetAsync(id, cancellationToken);
        }

        public Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.ExistsAsync(id, cancellationToken);

        public Task<Note?> FindByLinkedPathAsync(string linkedFilePath, CancellationToken cancellationToken = default) =>
            inner.FindByLinkedPathAsync(linkedFilePath, cancellationToken);

        public Task<IReadOnlyList<NoteSummary>> ListSummariesAsync(string? searchTerm, int limit, int offset, CancellationToken cancellationToken = default) =>
            inner.ListSummariesAsync(searchTerm, limit, offset, cancellationToken);

        public Task<int> CountAsync(string? searchTerm, CancellationToken cancellationToken = default) =>
            inner.CountAsync(searchTerm, cancellationToken);

        public Task<IReadOnlyList<NoteSummary>> ListSummariesAsync(
            string? searchTerm, NoteListScope scope, int limit, int offset, CancellationToken cancellationToken = default) =>
            inner.ListSummariesAsync(searchTerm, scope, limit, offset, cancellationToken);

        public Task<int> CountAsync(string? searchTerm, NoteListScope scope, CancellationToken cancellationToken = default) =>
            inner.CountAsync(searchTerm, scope, cancellationToken);

        public Task<bool> SetFolderAsync(Guid id, Guid? folderId, CancellationToken cancellationToken = default) =>
            inner.SetFolderAsync(id, folderId, cancellationToken);

        public Task<IReadOnlyList<Note>> ListOpenTabsAsync(CancellationToken cancellationToken = default) =>
            inner.ListOpenTabsAsync(cancellationToken);

        public Func<Task>? BeforeListFolders { get; set; }

        public async Task<IReadOnlyDictionary<Guid, Guid?>> ListFoldersAsync(IReadOnlyCollection<Guid> noteIds, CancellationToken cancellationToken = default)
        {
            if (BeforeListFolders != null)
            {
                await BeforeListFolders();
            }

            return await inner.ListFoldersAsync(noteIds, cancellationToken);
        }

        public Task<int> GetNextTabOrderAsync(CancellationToken cancellationToken = default) =>
            inner.GetNextTabOrderAsync(cancellationToken);

        public Task<DateTime?> GetUpdatedUtcAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.GetUpdatedUtcAsync(id, cancellationToken);

        public Task<NoteRewriteGuard?> GetRewriteGuardAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.GetRewriteGuardAsync(id, cancellationToken);

        public Task<NoteTabState?> GetTabStateAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.GetTabStateAsync(id, cancellationToken);

        public Task<NoteTitleSource?> GetTitleSourceAsync(Guid id, int maxChars, CancellationToken cancellationToken = default) =>
            inner.GetTitleSourceAsync(id, maxChars, cancellationToken);

        public Task InsertAsync(Note note, CancellationToken cancellationToken = default) =>
            inner.InsertAsync(note, cancellationToken);

        public Task<TitleWriteOutcome> SetTitleAsync(
            Guid id, string title, bool isAutomatic, DateTime expectedUpdatedUtc, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
            inner.SetTitleAsync(id, title, isAutomatic, expectedUpdatedUtc, updatedUtc, cancellationToken);

        public Task<int> SetLanguageAsync(Guid id, string languageId, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
            inner.SetLanguageAsync(id, languageId, updatedUtc, cancellationToken);

        public Task<int> SetWordWrapAsync(Guid id, bool wordWrap, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
            inner.SetWordWrapAsync(id, wordWrap, updatedUtc, cancellationToken);

        public Task<int> SetSpellCheckAsync(Guid id, bool spellCheck, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
            inner.SetSpellCheckAsync(id, spellCheck, updatedUtc, cancellationToken);

        public Task<int> SetFoldsAsync(Guid id, string? folds, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
            inner.SetFoldsAsync(id, folds, updatedUtc, cancellationToken);

        public Task<int> SetFormattingAsync(Guid id, string? formatting, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
            inner.SetFormattingAsync(id, formatting, updatedUtc, cancellationToken);

        public Task<string?> UpdateContentAsync(
            Guid id, string content, LineFunctionsWrite lineFunctions, int? caretOffset, string derivedTitle, DateTime expectedUpdatedUtc,
            DateTime updatedUtc, NoteSnapshotRequest snapshot, CancellationToken cancellationToken = default) =>
            inner.UpdateContentAsync(id, content, lineFunctions, caretOffset, derivedTitle, expectedUpdatedUtc, updatedUtc, snapshot, cancellationToken);

        public Task<int> UpdateAfterFileSaveAsync(
            Guid id, string title, string linkedFilePath, string encodingName, string content, LineFunctionsWrite lineFunctions,
            DateTime updatedUtc, NoteSnapshotRequest snapshot, CancellationToken cancellationToken = default) =>
            inner.UpdateAfterFileSaveAsync(id, title, linkedFilePath, encodingName, content, lineFunctions, updatedUtc, snapshot, cancellationToken);

        public Task<bool> UpdateLineFunctionsAsync(
            Guid id, string expectedContent, string? lineFunctions, DateTime expectedUpdatedUtc, DateTime updatedUtc,
            CancellationToken cancellationToken = default) =>
            inner.UpdateLineFunctionsAsync(id, expectedContent, lineFunctions, expectedUpdatedUtc, updatedUtc, cancellationToken);

        public Task<AppendOutcome?> AppendContentAsync(
            Guid id, string text, string derivedTitleIfEmpty, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
            inner.AppendContentAsync(id, text, derivedTitleIfEmpty, updatedUtc, cancellationToken);

        public Task<IReadOnlyList<NoteSummary>> FindByTitleAsync(string title, int limit, CancellationToken cancellationToken = default) =>
            inner.FindByTitleAsync(title, limit, cancellationToken);

        public Task<IReadOnlyList<NoteSummary>> ListByTitlePrefixAsync(string prefix, int limit, CancellationToken cancellationToken = default) =>
            inner.ListByTitlePrefixAsync(prefix, limit, cancellationToken);

        public Task<string?> GetTitleAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.GetTitleAsync(id, cancellationToken);

        public Task SetOpenStateAsync(Guid id, bool isOpen, int tabOrder, CancellationToken cancellationToken = default) =>
            inner.SetOpenStateAsync(id, isOpen, tabOrder, cancellationToken);

        public Task ReorderTabsAsync(IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default) =>
            inner.ReorderTabsAsync(orderedIds, cancellationToken);

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(id, cancellationToken);
    }

    /// <summary>The real note service with hooks around the tab's autosave, to inject a failure or a foreign write.</summary>
    private sealed class HookedNoteService(INoteService inner) : INoteService
    {
        public Func<Task>? BeforeSave { get; set; }

        public Func<Guid, Task>? AfterSave { get; set; }

        /// <summary>Awaited before a scoped page of the note list is read, with the page's offset.</summary>
        public Func<int, Task>? BeforeSearchPage { get; set; }

        public Task<Note> CreateAsync(string? title = null, string languageId = AppConstants.DEFAULT_LANGUAGE_ID, CancellationToken cancellationToken = default) =>
            inner.CreateAsync(title, languageId, cancellationToken);

        public Task<Note> CreateFromFileAsync(string path, CancellationToken cancellationToken = default) =>
            inner.CreateFromFileAsync(path, cancellationToken);

        public Task<Note?> FindByLinkedPathAsync(string path, CancellationToken cancellationToken = default) =>
            inner.FindByLinkedPathAsync(path, cancellationToken);

        public Task<Note> ReloadFromFileAsync(Guid id, string path, CancellationToken cancellationToken = default) =>
            inner.ReloadFromFileAsync(id, path, cancellationToken);

        public Task<IReadOnlyList<Note>> RestoreOpenTabsAsync(CancellationToken cancellationToken = default) =>
            inner.RestoreOpenTabsAsync(cancellationToken);

        public Task<IReadOnlyList<NoteSummary>> SearchAsync(string? term, CancellationToken cancellationToken = default) =>
            inner.SearchAsync(term, cancellationToken);

        public Task<IReadOnlyList<NoteSummary>> SearchPageAsync(string? term, int offset, CancellationToken cancellationToken = default) =>
            inner.SearchPageAsync(term, offset, cancellationToken);

        public Task<int> CountNotesAsync(string? term, CancellationToken cancellationToken = default) =>
            inner.CountNotesAsync(term, cancellationToken);

        public async Task<IReadOnlyList<NoteSummary>> SearchPageAsync(
            string? term, NoteListScope scope, int offset, CancellationToken cancellationToken = default)
        {
            if (BeforeSearchPage != null)
            {
                await BeforeSearchPage(offset);
            }

            return await inner.SearchPageAsync(term, scope, offset, cancellationToken);
        }

        public Task<int> CountNotesAsync(string? term, NoteListScope scope, CancellationToken cancellationToken = default) =>
            inner.CountNotesAsync(term, scope, cancellationToken);

        public Task<Note> CreateInFolderAsync(Guid? folderId, CancellationToken cancellationToken = default) =>
            inner.CreateInFolderAsync(folderId, cancellationToken);

        public Task<SaveContentResult> SaveContentAsync(Guid id, string content, int caretOffset, CancellationToken cancellationToken = default) =>
            inner.SaveContentAsync(id, content, caretOffset, cancellationToken);

        public Task<SaveContentResult> SaveContentAsync(
            Guid id, string content, int caretOffset, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default) =>
            HookAsync(id, () => inner.SaveContentAsync(id, content, caretOffset, expectedUpdatedUtc, cancellationToken));

        public Task<SaveContentResult> SaveContentAsync(
            Guid id, string content, int caretOffset, DateTime expectedUpdatedUtc, string? lineFunctions, CancellationToken cancellationToken = default) =>
            HookAsync(id, () => inner.SaveContentAsync(id, content, caretOffset, expectedUpdatedUtc, lineFunctions, cancellationToken));

        public Task<DateTime?> TrySaveLineFunctionsAsync(
            Guid id, string content, string? lineFunctions, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default) =>
            HookAsync(id, () => inner.TrySaveLineFunctionsAsync(id, content, lineFunctions, expectedUpdatedUtc, cancellationToken));

        private async Task<T> HookAsync<T>(Guid id, Func<Task<T>> save)
        {
            if (BeforeSave != null)
            {
                await BeforeSave();
            }

            var result = await save();

            if (AfterSave != null)
            {
                await AfterSave(id);
            }

            return result;
        }

        public Task RenameAsync(Guid id, string title, CancellationToken cancellationToken = default) =>
            inner.RenameAsync(id, title, cancellationToken);

        public Task<RenameResult> RenameAsync(Guid id, string title, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default) =>
            inner.RenameAsync(id, title, expectedUpdatedUtc, cancellationToken);

        public Task SetLanguageAsync(Guid id, string languageId, CancellationToken cancellationToken = default) =>
            inner.SetLanguageAsync(id, languageId, cancellationToken);

        public Task SetWordWrapAsync(Guid id, bool wordWrap, CancellationToken cancellationToken = default) =>
            inner.SetWordWrapAsync(id, wordWrap, cancellationToken);

        public Task SetSpellCheckAsync(Guid id, bool enabled, CancellationToken cancellationToken = default) =>
            inner.SetSpellCheckAsync(id, enabled, cancellationToken);

        public Task SetFoldsAsync(Guid id, string? folds, CancellationToken cancellationToken = default) =>
            inner.SetFoldsAsync(id, folds, cancellationToken);

        public Task SetFormattingAsync(Guid id, string? formatting, CancellationToken cancellationToken = default) =>
            inner.SetFormattingAsync(id, formatting, cancellationToken);

        public Task CloseTabAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.CloseTabAsync(id, cancellationToken);

        public Task ReopenTabAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.ReopenTabAsync(id, cancellationToken);

        public Task PersistTabOrderAsync(IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default) =>
            inner.PersistTabOrderAsync(orderedIds, cancellationToken);

        public Task SaveStreamedToFileAsync(
            Guid id, string path, Action<TextWriter> write, Encoding encoding, CancellationToken cancellationToken = default) =>
            inner.SaveStreamedToFileAsync(id, path, write, encoding, cancellationToken);

        public Task SaveToFileAsync(Guid id, string path, string content, Encoding encoding, CancellationToken cancellationToken = default) =>
            inner.SaveToFileAsync(id, path, content, encoding, cancellationToken);

        public Task SaveToFileAsync(
            Guid id, string path, string content, string? lineFunctions, Encoding encoding, CancellationToken cancellationToken = default) =>
            inner.SaveToFileAsync(id, path, content, lineFunctions, encoding, cancellationToken);

        public Task<string?> SaveUnsavedCopyAsync(Guid id, string content, CancellationToken cancellationToken = default) =>
            inner.SaveUnsavedCopyAsync(id, content, cancellationToken);

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(id, cancellationToken);

        public Task<AppendResult> AppendAsync(Guid id, string text, CancellationToken cancellationToken = default) =>
            inner.AppendAsync(id, text, cancellationToken);

        public Task<RewriteResult> RemoveTrailingTextAsync(
            Guid id,
            string trailing,
            DateTime? expectedUpdatedUtc,
            CancellationToken cancellationToken = default) =>
            inner.RemoveTrailingTextAsync(id, trailing, expectedUpdatedUtc, cancellationToken);

        public Task<Note?> FindByTitleAsync(string title, CancellationToken cancellationToken = default) =>
            inner.FindByTitleAsync(title, cancellationToken);

        public Task<IReadOnlyList<NoteSummary>> ListTemplatesAsync(CancellationToken cancellationToken = default) =>
            inner.ListTemplatesAsync(cancellationToken);

        public Task<Note> CreateWithContentAsync(string? title, string content, bool openTab, CancellationToken cancellationToken = default) =>
            inner.CreateWithContentAsync(title, content, openTab, cancellationToken);

        public Task<Note> CreateWithContentAsync(
            string? title, string content, string? lineFunctions, bool openTab, CancellationToken cancellationToken = default) =>
            inner.CreateWithContentAsync(title, content, lineFunctions, openTab, cancellationToken);

        public Task<IReadOnlyList<NoteVersionSummary>> ListVersionsAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.ListVersionsAsync(id, cancellationToken);

        public Task<NoteVersion?> GetVersionAsync(Guid versionId, CancellationToken cancellationToken = default) =>
            inner.GetVersionAsync(versionId, cancellationToken);

        public Task<RewriteResult> TryRewriteAsync(
            Guid id, string content, DateTime expectedUpdatedUtc, NoteVersionReason reason, CancellationToken cancellationToken = default) =>
            inner.TryRewriteAsync(id, content, expectedUpdatedUtc, reason, cancellationToken);

        public Task<RewriteResult> TryRewriteAsync(
            Guid id, string content, string? lineFunctions, DateTime expectedUpdatedUtc, NoteVersionReason reason, CancellationToken cancellationToken = default) =>
            inner.TryRewriteAsync(id, content, lineFunctions, expectedUpdatedUtc, reason, cancellationToken);

        public Task<RewriteResult> RestoreVersionAsync(
            Guid id, Guid versionId, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default) =>
            inner.RestoreVersionAsync(id, versionId, expectedUpdatedUtc, cancellationToken);
    }
}
