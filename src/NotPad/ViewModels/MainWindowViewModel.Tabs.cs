using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    private const int MAX_RECENTLY_CLOSED_TABS = 50;

    private const int LAST_TAB_SHORTCUT_NUMBER = 9;
    private const string HUGE_FILE_BUSY_MESSAGE = "Wait for the file to finish saving, then try again.";

    /// <summary>
    /// The open tabs by note id, for the sync thread. Written only on the UI thread, where tabs are added and removed;
    /// read from the sync pool through <see cref="IsNoteBeingEdited"/>, which is why it is concurrent.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, NoteTabViewModel> _openTabsById = new();

    /// <summary>Note ids in close order, newest last, for Ctrl+Shift+T. Session-only.</summary>
    private readonly List<Guid> _recentlyClosed = [];

    /// <summary>Every open tab, shown or not; persisted order. The strip shows <see cref="VisibleTabs"/>.</summary>
    public ObservableCollection<NoteTabViewModel> OpenTabs { get; } = [];

    /// <summary>The open tabs the strip shows: those in the folder the dropdown has selected, in <see cref="OpenTabs"/> order.</summary>
    public ObservableCollection<NoteTabViewModel> VisibleTabs { get; } = [];

    [ObservableProperty]
    public partial NoteTabViewModel? SelectedTab { get; set; }

    public bool HasSelectedTab => SelectedTab != null;

    /// <summary>The editor toolbar and status extras apply to any editable tab, huge or not (but not while streaming).</summary>
    public bool IsEditorActive => SelectedTab is { IsStreaming: false };

    partial void OnSelectedTabChanged(NoteTabViewModel? value)
    {
        if (value != null)
        {
            _activeTabByScope[Folders.Scope] = value.Id;
        }

        OnPropertyChanged(nameof(HasSelectedTab));
        OnPropertyChanged(nameof(IsEditorActive));
        NotifySelectedTabCapabilities();
        SyncSelectedNoteToActiveTab();
        RightPanel.Todos?.ShowTab(value);
        _ = ExecuteGuardedAsync(() => ApplySelectedTabAsync(value, CancellationToken.None), nameof(OnSelectedTabChanged));
    }

    [RelayCommand]
    private Task NewNoteAsync() => ExecuteGuardedAsync(
        async () =>
        {
            await FlushPendingEditsAsync(CancellationToken.None);

            // Filed where the user is looking, so it does not vanish from a folder-scoped board.
            var note = await CreateNoteInScopeAsync(CancellationToken.None);
            ActivateTab(AddTab(note));

            await PersistTabOrderAsync(CancellationToken.None);
            await RefreshNotesAsync(CancellationToken.None);
        },
        nameof(NewNoteAsync));

    [RelayCommand]
    private Task CloseTabAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab != null)
            {
                await CloseAndPersistAsync(tab, CancellationToken.None);
            }
        },
        nameof(CloseTabAsync));

    /// <summary>Ctrl+Tab / Ctrl+PageDown: the next tab, wrapping round.</summary>
    [RelayCommand]
    private void SelectNextTab() => CycleTab(1);

    /// <summary>Ctrl+Shift+Tab / Ctrl+PageUp: the previous tab, wrapping round.</summary>
    [RelayCommand]
    private void SelectPreviousTab() => CycleTab(-1);

    /// <summary>Ctrl+1..8 pick that tab; Ctrl+9 is always the last one, as in a browser.</summary>
    [RelayCommand]
    private void SelectTabAt(int number)
    {
        if (VisibleTabs.Count == 0 || number < 1)
        {
            return;
        }

        var index = number >= LAST_TAB_SHORTCUT_NUMBER ? VisibleTabs.Count - 1 : number - 1;
        if (index < VisibleTabs.Count)
        {
            SelectedTab = VisibleTabs[index];
        }
    }

    /// <summary>Ctrl+Shift+T: brings back the most recently closed tab that still exists.</summary>
    [RelayCommand]
    private Task ReopenClosedTabAsync() => ExecuteGuardedAsync(
        async () =>
        {
            while (_recentlyClosed.Count > 0)
            {
                var noteId = _recentlyClosed[^1];
                if (FindOpenTab(noteId) != null)
                {
                    _recentlyClosed.Remove(noteId);
                    continue;
                }

                // ExistsAsync can throw on a busy database; the id stays on the stack until the answer is known.
                if (!await _noteRows.ExistsAsync(noteId, CancellationToken.None))
                {
                    _recentlyClosed.Remove(noteId);
                    continue;
                }

                _recentlyClosed.Remove(noteId);
                await OpenNoteAsync(noteId);

                // OpenNoteAsync reports its own failure; a tab that did not open stays reopenable.
                if (FindOpenTab(noteId) == null)
                {
                    RememberClosedTab(noteId);
                }

                return;
            }

            StatusBar.ShowTransientMessage("No closed tabs to reopen.");
        },
        nameof(ReopenClosedTabAsync));

    private void CycleTab(int step)
    {
        if (VisibleTabs.Count == 0 || (VisibleTabs.Count == 1 && SelectedTab != null))
        {
            return;
        }

        // With no active tab, the next one is the first and the previous one the last.
        var current = SelectedTab == null ? (step > 0 ? -1 : VisibleTabs.Count) : VisibleTabs.IndexOf(SelectedTab);
        SelectedTab = VisibleTabs[QuickSwitcherViewModel.Wrap(current + step, VisibleTabs.Count)];
    }

    private void RememberClosedTab(Guid noteId)
    {
        _recentlyClosed.Remove(noteId);
        _recentlyClosed.Add(noteId);
        if (_recentlyClosed.Count > MAX_RECENTLY_CLOSED_TABS)
        {
            _recentlyClosed.RemoveAt(0);
        }
    }

    private async Task CloseAndPersistAsync(NoteTabViewModel tab, CancellationToken cancellationToken)
    {
        var wasSelected = ReferenceEquals(SelectedTab, tab);
        var index = VisibleTabs.IndexOf(tab);
        var scope = Folders.Scope;
        if (!await CloseTabCoreAsync(tab, cancellationToken))
        {
            return;
        }

        // Like a browser: closing the active tab activates its right-hand neighbour, else the left, among the
        // tabs this folder shows; closing a background tab leaves the active one alone. The index means nothing
        // once the folder changed during the close (a save prompt is awaited), so then only an invalid selection is fixed.
        if (wasSelected && scope == Folders.Scope && VisibleTabs.Count > 0)
        {
            SelectedTab = VisibleTabs[Math.Clamp(index, 0, VisibleTabs.Count - 1)];
        }
        else if (SelectedTab == null || !VisibleTabs.Contains(SelectedTab))
        {
            await SelectNeighbourAsync(cancellationToken);
        }

        await PersistTabOrderAsync(cancellationToken);
        await RefreshNotesAsync(cancellationToken);
    }

    /// <summary>
    /// Prompts for unsaved file changes, then marks the note closed and drops its tab. False when the
    /// user cancelled. Selection, tab order and the board are the caller's to update.
    /// </summary>
    private async Task<bool> CloseTabCoreAsync(NoteTabViewModel tab, CancellationToken cancellationToken)
    {
        // Two closes of one tab (Close Others while its X is clicked) must not both run: the second
        // would find a disposed, emptied buffer and offer to save it over the file.
        if (tab.IsClosing || !OpenTabs.Contains(tab))
        {
            return false;
        }

        tab.IsClosing = true;
        try
        {
            return await CloseTabGuardedAsync(tab, cancellationToken);
        }
        finally
        {
            tab.IsClosing = false;
        }
    }

    private async Task<bool> CloseTabGuardedAsync(NoteTabViewModel tab, CancellationToken cancellationToken)
    {
        if (!await ResolveUnsavedFileChangesAsync(tab, cancellationToken))
        {
            return false;
        }

        // A huge-file tab is a real note whose edits live in the file, not the buffer: mark the note
        // closed (the row stays), then tear down the disk reader.
        if (tab.IsHugeFile)
        {
            await _notes.CloseTabAsync(tab.Id, cancellationToken);
            RememberClosedTab(tab.Id);
            RemoveTab(tab);
            return true;
        }

        await tab.FlushAsync(cancellationToken);

        // A save the database refused (locked by another copy), or one lost to another copy with no conflict file, leaves
        // the text only in the buffer, which closing disposes: it goes to the conflicts folder as at shutdown, and if even
        // that fails the tab stays open.
        if (tab.HoldsUnsavedText)
        {
            if (await tab.SaveUnsavedCopyIfPendingAsync(cancellationToken) is not { } copyPath)
            {
                StatusBar.ShowStickyMessage($"\"{tab.Title}\" could not be saved, so its tab was kept open. Try closing it again in a moment.");
                return false;
            }

            Log.Warn($"MainWindow - Unsaved edits were written to the conflicts folder on close. NoteId={tab.Id} Path={copyPath}");
            StatusBar.ShowStickyMessage($"\"{tab.Title}\" could not be saved; its unsaved text was written to {Path.GetDirectoryName(copyPath)}.");
        }

        // Closing sets is_open = 0 and nothing else; the note stays on the board.
        await _notes.CloseTabAsync(tab.Id, cancellationToken);

        RememberClosedTab(tab.Id);
        RemoveTab(tab);
        return true;
    }

    /// <summary>
    /// Offers Save / Don't save / Cancel for edits that would be lost with the tab: a huge file's, or a linked
    /// note's not yet written to its file. False when the user cancelled or the save did not happen.
    /// </summary>
    private async Task<bool> ResolveUnsavedFileChangesAsync(NoteTabViewModel tab, CancellationToken cancellationToken)
    {
        if (tab.IsHugeFile)
        {
            // A save or replace rewriting the file in place must finish before its reader is torn down.
            if (tab.HugeFile is { IsBusy: true })
            {
                StatusBar.ShowTransientMessage(HUGE_FILE_BUSY_MESSAGE);
                return false;
            }

            if (tab.HugeFile is { IsModified: true })
            {
                var answer = await Dialogs.AskSaveChangesAsync(tab.DescribeForPrompt());
                if (answer == SaveChangesResult.Cancel)
                {
                    return false;
                }

                // A save that did not happen (busy, or the write failed) keeps the tab and its edits open.
                if (answer == SaveChangesResult.Save && !await tab.HugeFile.SaveAsync())
                {
                    return false;
                }
            }

            return true;
        }

        // Hash compare, not the optimistic dirty flag: a note edited then reverted to exactly the file's
        // content has "no changes" and must not prompt.
        if (tab.HasUnsavedFileChanges)
        {
            var answer = await Dialogs.AskSaveChangesAsync(tab.DescribeForPrompt());

            if (answer == SaveChangesResult.Cancel)
            {
                return false;
            }

            if (answer == SaveChangesResult.Save)
            {
                if (tab.LinkedFilePath == null)
                {
                    await SaveTabAsAsync(tab, cancellationToken);
                }
                else if (!await WriteTabToFileAsync(tab, tab.LinkedFilePath, cancellationToken))
                {
                    // Not overwritten: the tab stays open with its text rather than closing on an unsaved edit.
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Whether a note's linked file is too large for the ordinary editor and belongs in the huge-file one.</summary>
    private static bool IsHugeLinkedFile(string? path)
    {
        if (path == null || IsRecordingExtension(path))
        {
            return false;
        }

        try
        {
            FileInfo info = new(path);
            return info.Exists && info.Length > AppConstants.LARGE_TEXT_FILE_BYTES;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static bool IsRecordingExtension(string path) =>
        string.Equals(Path.GetExtension(path), AppConstants.RECORDING_EXTENSION, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Adds a tab for a note; a note whose linked file is too large for the ordinary editor gets the huge-file editor,
    /// which works straight from disk. Shown in the strip only when the selected folder shows it; callers activate it
    /// with <see cref="ActivateTab"/>.
    /// </summary>
    private NoteTabViewModel AddTab(Note note)
    {
        if (IsHugeLinkedFile(note.LinkedFilePath))
        {
            LargeFileViewModel largeFile = new(note.LinkedFilePath!, Log, _languages);
            var hugeTab = NoteTabViewModel.CreateHugeFile(note, largeFile, _notes, _noteRows, _languages, Dialogs, Log);
            TrackTab(hugeTab);

            // The one-time scan runs in the background; the tab is already on screen showing progress.
            _ = largeFile.InitializeAsync();
            return hugeTab;
        }

        NoteTabViewModel tab = new(note, _notes, _noteRows, _languages, Dialogs, Log);
        TrackTab(tab);

        if (tab.IsFileBacked)
        {
            // The text is on disk, not in the row: stream it in while the tab is already on screen.
            _ = ExecuteGuardedAsync(() => tab.StreamFromFileAsync(CancellationToken.None), nameof(AddTab));
        }

        return tab;
    }

    /// <summary>Subscribes to a new tab and adds it to the open tabs (and the strip, when its folder is shown).</summary>
    private void TrackTab(NoteTabViewModel tab)
    {
        tab.CloseRequested += OnTabCloseRequested;
        tab.TabCommandRequested += OnTabCommandRequested;
        tab.PropertyChanged += OnTabPropertyChanged;
        tab.AutosaveBlocked += OnAutosaveBlocked;
        OpenTabs.Add(tab);
        _openTabsById[tab.Id] = tab;
        if (IsShown(tab))
        {
            VisibleTabs.Add(tab);
        }
    }

    private void UnsubscribeTab(NoteTabViewModel tab)
    {
        tab.CloseRequested -= OnTabCloseRequested;
        tab.TabCommandRequested -= OnTabCommandRequested;
        tab.PropertyChanged -= OnTabPropertyChanged;
        tab.AutosaveBlocked -= OnAutosaveBlocked;
    }

    private void RemoveTab(NoteTabViewModel tab)
    {
        UnsubscribeTab(tab);
        VisibleTabs.Remove(tab);
        OpenTabs.Remove(tab);

        // Only this tab's entry: a second tab over the same note (never expected) keeps its own.
        _openTabsById.TryRemove(new KeyValuePair<Guid, NoteTabViewModel>(tab.Id, tab));
        tab.Dispose();

        if (tab.HadLargeDocument)
        {
            ReclaimLargeAllocations();
        }
    }

    /// <summary>
    /// Gives a just-closed large note's memory back to the operating system. .NET keeps freed gigabytes on its own
    /// heap, so only a compacting collection shrinks the working set; run only after a multi-gigabyte note closes.
    /// </summary>
    private static void ReclaimLargeAllocations()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>Creates an untitled note when the last one has just been deleted, so the app is never empty.</summary>
    private async Task EnsureANoteIsOpenAsync(CancellationToken cancellationToken)
    {
        // Every note, not the board's filtered count: a search or folder with no matches left is not an empty app.
        if (OpenTabs.Count > 0 || await _notes.CountNotesAsync(null, cancellationToken) > 0)
        {
            return;
        }

        ActivateTab(AddTab(await CreateNoteInScopeAsync(cancellationToken)));
        await RefreshNotesAsync(cancellationToken);
    }

    private async Task SelectNeighbourAsync(CancellationToken cancellationToken)
    {
        SelectedTab = VisibleTabs.Count > 0 ? VisibleTabs[^1] : null;

        if (SelectedTab == null)
        {
            await Attachments.LoadAsync(null, cancellationToken);
            await QuickNotes.LoadAsync(null, cancellationToken);
        }
    }

    private async Task SelectRestoredTabAsync(CancellationToken cancellationToken)
    {
        // Only the restored folder's tabs: a stored active note that folder hides is not selected, the folder wins.
        if (VisibleTabs.Count == 0)
        {
            await Attachments.LoadAsync(null, cancellationToken);
            await QuickNotes.LoadAsync(null, cancellationToken);
            return;
        }

        if (SelectedTab != null)
        {
            // A startup file argument already chose one, and it is the one the user asked for.
            return;
        }

        var storedId = await _appMeta.GetAsync(AppConstants.META_KEY_ACTIVE_NOTE_ID, cancellationToken);
        if (Guid.TryParse(storedId, out var activeId))
        {
            foreach (var tab in VisibleTabs)
            {
                if (tab.Id == activeId)
                {
                    SelectedTab = tab;
                    return;
                }
            }
        }

        SelectedTab = VisibleTabs[0];
    }

    private async Task ApplySelectedTabAsync(NoteTabViewModel? tab, CancellationToken cancellationToken)
    {
        // Ctrl+Tab held down starts one of these per tab. After every await, a newer selection wins,
        // so the panels (and the note a capture lands on) always follow the visible tab.
        await FlushPendingEditsAsync(cancellationToken);
        if (!ReferenceEquals(SelectedTab, tab))
        {
            return;
        }

        if (tab == null)
        {
            await Attachments.LoadAsync(null, cancellationToken);
            await QuickNotes.LoadAsync(null, cancellationToken);
            return;
        }

        await _appMeta.SetAsync(
            AppConstants.META_KEY_ACTIVE_NOTE_ID,
            tab.Id.ToString("D", CultureInfo.InvariantCulture),
            cancellationToken);
        if (!ReferenceEquals(SelectedTab, tab))
        {
            return;
        }

        await Attachments.LoadAsync(tab.Id, cancellationToken);
        if (ReferenceEquals(SelectedTab, tab))
        {
            await QuickNotes.LoadAsync(tab.Id, cancellationToken);
        }
    }

    private Task PersistTabOrderAsync(CancellationToken cancellationToken)
    {
        List<Guid> ordered = [];
        foreach (var tab in OpenTabs)
        {
            ordered.Add(tab.Id);
        }

        return _notes.PersistTabOrderAsync(ordered, cancellationToken);
    }

    public NoteTabViewModel? FindOpenTab(Guid noteId) => OpenTabs.FirstOrDefault(tab => tab.Id == noteId);

    /// <summary>
    /// How linked paths compare: ignoring case on Windows only, as the store's own lookup does. On Linux two names
    /// differing in case are two files.
    /// </summary>
    internal static StringComparison LinkedPathComparison { get; } =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>The open tab bound to <paramref name="fullPath"/>, compared by <see cref="LinkedPathComparison"/>.</summary>
    private NoteTabViewModel? FindTabByLinkedPath(string fullPath) =>
        OpenTabs.FirstOrDefault(tab => string.Equals(tab.LinkedFilePath, fullPath, LinkedPathComparison));

    private void OnTabCloseRequested(object? sender, EventArgs e)
    {
        if (sender is NoteTabViewModel tab)
        {
            _ = ExecuteGuardedAsync(() => CloseAndPersistAsync(tab, CancellationToken.None), nameof(OnTabCloseRequested));
        }
    }

    /// <summary>A tab's title changed (its first line, a rename, another writer): only its row follows, in place.</summary>
    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not NoteTabViewModel tab)
        {
            return;
        }

        if (e.PropertyName == nameof(NoteTabViewModel.Title))
        {
            FindRow(tab.Id)?.ApplyTitle(tab.Title);
        }
        else if (ReferenceEquals(tab, SelectedTab)
                 && e.PropertyName is nameof(NoteTabViewModel.LanguageId)
                     or nameof(NoteTabViewModel.LinkedFilePath)
                     or nameof(NoteTabViewModel.IsStreaming)
                     or nameof(NoteTabViewModel.IsFileBacked))
        {
            // Adopting a large file makes the tab file-backed (no history); a code language has no spelling.
            NotifySelectedTabCapabilities();
        }
    }

    private void OnTabCommandRequested(object? sender, TabCommand command)
    {
        if (sender is NoteTabViewModel tab)
        {
            _ = ExecuteGuardedAsync(() => RunTabCommandAsync(tab, command), nameof(OnTabCommandRequested));
        }
    }

    /// <summary>When the selection is gone or hidden: <paramref name="keep"/> if the strip still shows it, else the last visible tab.</summary>
    private void SelectKeepOrLastVisible(NoteTabViewModel keep)
    {
        if (SelectedTab == null || !VisibleTabs.Contains(SelectedTab))
        {
            SelectedTab = VisibleTabs.Contains(keep) ? keep : VisibleTabs.LastOrDefault();
        }
    }

    /// <summary>Closes <paramref name="targets"/> with <paramref name="keep"/> active throughout; a Cancel on any prompt stops the batch.</summary>
    private async Task CloseTabsAsync(NoteTabViewModel keep, IReadOnlyList<NoteTabViewModel> targets)
    {
        SelectedTab = keep;
        foreach (var target in targets)
        {
            if (!OpenTabs.Contains(target))
            {
                continue;
            }

            var closed = await CloseTabCoreAsync(target, CancellationToken.None);
            SelectKeepOrLastVisible(keep);

            if (!closed && OpenTabs.Contains(target))
            {
                break;   // the user cancelled this tab's save prompt
            }
        }

        SelectKeepOrLastVisible(keep);
        await PersistTabOrderAsync(CancellationToken.None);
        await RefreshNotesAsync(CancellationToken.None);
    }

    private async Task RunTabCommandAsync(NoteTabViewModel tab, TabCommand command)
    {
        switch (command)
        {
            case TabCommand.CloseOthers:
                await CloseTabsAsync(tab, VisibleTabs.Where(other => other != tab).ToList());
                break;

            case TabCommand.CloseToTheRight:
                await CloseTabsAsync(tab, VisibleTabs.Skip(VisibleTabs.IndexOf(tab) + 1).ToList());
                break;

            case TabCommand.CopyFilePath when tab.LinkedFilePath != null:
                await _clipboard.SetTextAsync(tab.LinkedFilePath);
                StatusBar.ShowTransientMessage("File path copied.");
                break;

            case TabCommand.RevealInFolder when tab.LinkedFilePath != null:
                if (!_shell.TryRevealFileInFolder(tab.LinkedFilePath))
                {
                    StatusBar.ShowTransientMessage("Could not show the file in its folder.");
                }

                break;

            case TabCommand.ShowHistory:
                SelectedTab = tab;
                await ShowHistoryForAsync(tab);
                break;

            default:
                break;   // a guarded case whose condition did not hold (no linked file)
        }
    }

    /// <summary>Surfaces a lost autosave without interrupting the typing that produced it.</summary>
    private void OnAutosaveBlocked(object? sender, string message) => StatusBar.ShowStickyMessage(message);
}
