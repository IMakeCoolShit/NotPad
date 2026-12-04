using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>Milliseconds of idle typing in the search box before the query runs.</summary>
    private const int SEARCH_DEBOUNCE_MS = 250;

    private int _notesRefreshGeneration;

    private readonly DispatcherTimer _searchTimer;

    public ObservableCollection<NoteListItemViewModel> Notes { get; } = [];

    /// <summary>The note list row that mirrors the active tab, so the side panel shows where you are.</summary>
    [ObservableProperty]
    public partial NoteListItemViewModel? SelectedNoteItem { get; set; }

    [ObservableProperty]
    public partial string SearchTerm { get; set; } = string.Empty;

    /// <summary>How many notes match the current search, including the ones not yet shown.</summary>
    [ObservableProperty]
    public partial int TotalNoteCount { get; set; }

    /// <summary>True when the board is showing fewer notes than match the search.</summary>
    public bool HasMoreNotes => Notes.Count < TotalNoteCount;

    /// <summary>"Showing 200 of 5312", shown only while something is being withheld.</summary>
    public string NoteCountText =>
        string.Create(CultureInfo.InvariantCulture, $"Showing {Notes.Count} of {TotalNoteCount}");

    public Task RenameNoteAsync(Guid noteId) => ExecuteGuardedAsync(
        async () =>
        {
            var row = FindRow(noteId);

            // An open tab knows its title even when its row is not on a loaded page; failing both, the row says.
            var current = FindOpenTab(noteId)?.Title
                ?? row?.Title
                ?? await _noteRows.GetTitleAsync(noteId, CancellationToken.None)
                ?? AppConstants.UNTITLED_NOTE_TITLE;

            var title = await Dialogs.PromptTextAsync("Rename note", "Title", current);
            if (string.IsNullOrWhiteSpace(title) || string.Equals(title, current, StringComparison.Ordinal))
            {
                return;
            }

            var tab = FindOpenTab(noteId);
            if (tab != null)
            {
                // The row follows through OnTabPropertyChanged.
                await tab.ApplyTitleAsync(title, CancellationToken.None);
            }
            else
            {
                var result = await _notes.RenameAsync(noteId, title, expectedUpdatedUtc: default, CancellationToken.None);
                row?.ApplyTitle(result.Title);
            }
        },
        nameof(RenameNoteAsync));

    /// <summary>The one path in the application that removes a note. Confirmed, and never silent.</summary>
    /// <remarks>
    /// The row is deleted before the tab is removed, so a failed delete leaves the tab and its unsaved typing intact.
    /// A note being recorded cannot be deleted: the recording's insert on stop would fail its foreign key.
    /// </remarks>
    public Task DeleteNoteAsync(Guid noteId) => ExecuteGuardedAsync(
        async () =>
        {
            if (Attachments.IsRecordingNote(noteId))
            {
                await Dialogs.ShowErrorAsync(
                    "Recording in progress",
                    "This note is being recorded. Stop the recording before deleting it, or the recording cannot be attached to anything.");
                return;
            }

            var row = FindRow(noteId);
            var title = row?.Title ?? AppConstants.UNTITLED_NOTE_TITLE;
            var attachmentCount = row?.AttachmentCount ?? 0;

            var message = attachmentCount > 0
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"Delete \"{title}\" and its {attachmentCount} attachment(s)? This cannot be undone.")
                : $"Delete \"{title}\"? This cannot be undone.";

            var confirmed = await Dialogs.ConfirmAsync(
                "Delete note",
                message,
                DialogButtons.DELETE,
                DialogButtons.CANCEL,
                destructive: true);

            if (!confirmed)
            {
                return;
            }

            await DeleteNoteRowAsync(noteId);
            NotifyHistoryChanged();

            var tab = FindOpenTab(noteId);
            if (tab != null)
            {
                // Only the deleted active tab hands focus on, to its neighbour as a close does; any other keeps it.
                var wasSelected = ReferenceEquals(SelectedTab, tab);
                var index = VisibleTabs.IndexOf(tab);
                RemoveTab(tab);
                if (wasSelected && index >= 0 && VisibleTabs.Count > 0)
                {
                    SelectedTab = VisibleTabs[Math.Clamp(index, 0, VisibleTabs.Count - 1)];
                }
                else if (SelectedTab == null)
                {
                    await SelectNeighbourAsync(CancellationToken.None);
                }
            }

            await RefreshNotesAsync(CancellationToken.None);
            await EnsureANoteIsOpenAsync(CancellationToken.None);

            StatusBar.ShowTransientMessage($"Deleted \"{title}\".");
        },
        nameof(DeleteNoteAsync));

    /// <summary>
    /// Deletes several notes after one confirmation that counts them and their attachments. One note goes through
    /// <see cref="DeleteNoteAsync"/>. The same rules hold per note: rows first, then tabs; nothing while one is recorded.
    /// </summary>
    public Task DeleteNotesAsync(IReadOnlyList<Guid> noteIds)
    {
        var ids = noteIds.Distinct().ToList();
        if (ids.Count == 1)
        {
            return DeleteNoteAsync(ids[0]);
        }

        return ExecuteGuardedAsync(
            async () =>
            {
                if (ids.Count == 0)
                {
                    return;
                }

                if (ids.Any(Attachments.IsRecordingNote))
                {
                    await Dialogs.ShowErrorAsync(
                        "Recording in progress",
                        "One of these notes is being recorded. Stop the recording before deleting it, or the recording cannot be attached to anything.");
                    return;
                }

                var attachmentCount = ids.Sum(id => FindRow(id)?.AttachmentCount ?? 0);
                var message = attachmentCount > 0
                    ? string.Create(
                        CultureInfo.InvariantCulture,
                        $"Delete {ids.Count} notes and their {attachmentCount} attachment(s)? This cannot be undone.")
                    : string.Create(CultureInfo.InvariantCulture, $"Delete {ids.Count} notes? This cannot be undone.");

                var confirmed = await Dialogs.ConfirmAsync(
                    "Delete notes",
                    message,
                    DialogButtons.DELETE,
                    DialogButtons.CANCEL,
                    destructive: true);

                if (!confirmed)
                {
                    return;
                }

                var selectedIndex = SelectedTab != null && ids.Contains(SelectedTab.Id) ? VisibleTabs.IndexOf(SelectedTab) : -1;
                var deleted = 0;
                try
                {
                    foreach (var noteId in ids)
                    {
                        await DeleteNoteRowAsync(noteId);
                        deleted++;

                        if (FindOpenTab(noteId) is { } tab)
                        {
                            RemoveTab(tab);
                        }
                    }
                }
                finally
                {
                    // Even when one delete fails, the ones before it are gone: the board and tabs must say so.
                    NotifyHistoryChanged();
                    if (selectedIndex >= 0 && (SelectedTab == null || ids.Contains(SelectedTab.Id)) && VisibleTabs.Count > 0)
                    {
                        SelectedTab = VisibleTabs[Math.Clamp(selectedIndex, 0, VisibleTabs.Count - 1)];
                    }
                    else if (SelectedTab == null)
                    {
                        await SelectNeighbourAsync(CancellationToken.None);
                    }

                    await RefreshNotesAsync(CancellationToken.None);
                    await EnsureANoteIsOpenAsync(CancellationToken.None);
                }

                StatusBar.ShowTransientMessage(string.Create(CultureInfo.InvariantCulture, $"Deleted {deleted} notes."));
            },
            nameof(DeleteNotesAsync));
    }

    partial void OnSearchTermChanged(string value)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>Points the side-panel selection at the active tab's note, if that note is on the board.</summary>
    private void SyncSelectedNoteToActiveTab() =>
        SelectedNoteItem = SelectedTab is { } tab ? Notes.FirstOrDefault(note => note.Id == tab.Id) : null;

    partial void OnSelectedNoteItemChanged(NoteListItemViewModel? value)
    {
        // Single-click a row to open it. A change synced from the active tab is already that tab, so select and open
        // do not loop. A list rebuild (_refreshingNotes) is not a click: a background write must not steal the tab.
        if (value != null && !_refreshingNotes && SelectedTab?.Id != value.Id)
        {
            _ = OpenNoteAsync(value.Id);
        }
    }

    partial void OnTotalNoteCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasMoreNotes));
        OnPropertyChanged(nameof(NoteCountText));
    }

    private bool _refreshingNotes;

    /// <summary>Appends the next page of notes to the board.</summary>
    [RelayCommand]
    private Task LoadMoreNotesAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var generation = _notesRefreshGeneration;
            var page = await _notes.SearchPageAsync(SearchTerm, Folders.Scope, Notes.Count, CancellationToken.None);

            // A refresh since (another search or folder) has rebuilt the board; this page belongs to the old one.
            if (generation != _notesRefreshGeneration)
            {
                return;
            }

            // An autosave since the first page moves a note to the top and shifts the rest down by one, so the next
            // page can repeat a note already shown.
            var shownIds = Notes.Select(note => note.Id).ToHashSet();
            foreach (var summary in page)
            {
                if (!shownIds.Add(summary.Id))
                {
                    continue;
                }

                Notes.Add(CreateRow(summary));
            }

            OnPropertyChanged(nameof(HasMoreNotes));
            OnPropertyChanged(nameof(NoteCountText));
        },
        nameof(LoadMoreNotesAsync));

    /// <summary>Deletes the note's row, then drops it from Back/Forward and its attachments' thumbnails from the cache.</summary>
    private async Task DeleteNoteRowAsync(Guid noteId)
    {
        // The attachment ids have to be read before the cascade removes the rows that name them.
        var attachments = await _attachmentRows.ListForNoteAsync(noteId, CancellationToken.None);

        await _notes.DeleteAsync(noteId, CancellationToken.None);
        _history.Forget(noteId);
        foreach (var attachment in attachments)
        {
            _thumbnails.Invalidate(attachment.Id);
        }
    }

    private async Task RefreshNotesAsync(CancellationToken cancellationToken)
    {
        // A slower query for an older search term must not overwrite a newer one's rows.
        var generation = ++_notesRefreshGeneration;
        var scope = Folders.Scope;
        var summaries = await _notes.SearchPageAsync(SearchTerm, scope, 0, cancellationToken);
        var total = await _notes.CountNotesAsync(SearchTerm, scope, cancellationToken);
        if (generation != _notesRefreshGeneration)
        {
            return;
        }

        // Rebuilding the rows makes the list control move its selection, which writes back through SelectedNoteItem;
        // open-on-select is suppressed meanwhile so a refresh never switches the user's tab.
        _refreshingNotes = true;
        try
        {
            Notes.Clear();
            foreach (var summary in summaries)
            {
                Notes.Add(CreateRow(summary));
            }

            TotalNoteCount = total;
            OnPropertyChanged(nameof(HasMoreNotes));
            OnPropertyChanged(nameof(NoteCountText));
            SyncSelectedNoteToActiveTab();
        }
        finally
        {
            _refreshingNotes = false;
        }
    }

    /// <summary>A board row for a summary, titled from the note's open tab when it has one.</summary>
    /// <remarks>
    /// The tab's title is newer than any row read: a title typed between the refresh's query and its render would
    /// otherwise be lost until the next change.
    /// </remarks>
    private NoteListItemViewModel CreateRow(NoteSummary summary)
    {
        NoteListItemViewModel row = new(summary, _languages.GetDisplayName(summary.LanguageId), this);
        if (FindOpenTab(summary.Id) is { } tab)
        {
            row.ApplyTitle(tab.Title);
        }

        return row;
    }

    private NoteListItemViewModel? FindRow(Guid noteId)
    {
        foreach (var row in Notes)
        {
            if (row.Id == noteId)
            {
                return row;
            }
        }

        return null;
    }

    private void OnSearchTick(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        _ = ExecuteGuardedAsync(() => RefreshNotesAsync(CancellationToken.None), nameof(OnSearchTick));
    }
}
