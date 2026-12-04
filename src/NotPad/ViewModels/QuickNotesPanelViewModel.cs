using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The quick notes parked beside the current note, and what happens to them.</summary>
/// <remarks>
/// <para>
/// A quick note is never in the note's text until the user puts it there. Pulling one in (a drag
/// onto the editor, a double-click, the Insert verb) writes its text and removes the card; the
/// card is a queue entry, not a copy. Deleting throws it away without touching the note, and the
/// "Deleted N. Undo" bar (or Ctrl+Z) brings it back, which is why no delete asks first.
/// </para>
/// <para>
/// Selection order is remembered: when several cards go in together (insert, copy, send) they land in the order
/// they were ticked, each on its own line with an empty line between.
/// </para>
/// <para>
/// <see cref="Items"/> holds every loaded card in display order (pinned, then manual order, then time);
/// <see cref="ShownItems"/> is what the filter lets through, and is what the list binds to. Both are
/// edited in place rather than rebuilt, so a refresh keeps the card objects, their selection and the
/// focused container. A reorder stores the order of the loaded cards, never a filtered subset, and writes only the
/// cards whose place changed.
/// </para>
/// <para>
/// Every write that a later one could overtake goes through one queue (<see cref="EnqueueWriteAsync"/>): the
/// removes and restores of an editor undo/redo, deletes and their undo, pins and order. Each repository call runs on
/// its own pooled connection, so without the queue a fast Ctrl+Z, Ctrl+Y, Ctrl+Z (or a held Alt+Down) could commit
/// out of order and lose cards or store an older order than the one on screen.
/// </para>
/// </remarks>
internal sealed partial class QuickNotesPanelViewModel(IQuickNoteRepository quickNotes, IDialogService dialogs, ILogSink log)
    : ViewModelBase(dialogs, log), IQuickNoteCommands
{
    internal const string INSERT_SEPARATOR = "\n\n";
    internal const string EMPTY_EDIT_MESSAGE = "A quick note can't be empty. Delete it instead.";
    internal const string FILTERED_REORDER_MESSAGE = "Clear the filter to reorder.";
    internal const string CROSS_GROUP_MESSAGE = "Pinned quick notes stay above the rest; pin or unpin to move one across.";
    internal const string SEND_FAILED_MESSAGE = "Could not add to that note.";
    internal const string SEND_NOTE_MISSING_MESSAGE = "That note is gone.";
    internal const string SEND_NOT_APPENDABLE_MESSAGE = "That note can't take text right now (still loading, or a large or linked file).";
    internal const string EDIT_KEPT_AS_NEW_MESSAGE = "That quick note changed elsewhere; your edit was kept as a new quick note.";
    internal const string REDO_KEPT_MESSAGE = "A quick note was changed after the undo, so it was kept.";
    internal const string UNDO_FAILED_MESSAGE = "The note is gone; the quick notes could not be restored.";
    internal const string COPIED_MESSAGE = "Copied.";
    internal const string SENT_MESSAGE = "Added to the note.";

    private readonly List<QuickNoteItemViewModel> _selectionOrder = [];
    private readonly Dictionary<Guid, QuickNote> _restoredForRedo = [];
    private readonly HashSet<Guid> _savingEdits = [];
    private Task _writeQueue = Task.CompletedTask;
    private Task _queuedOrderWrite = Task.CompletedTask;
    private bool _orderWriteQueued;
    private IReadOnlyList<Guid> _sendIds = [];
    private CancellationTokenSource? _filterCancellation;
    private QuickNoteStamp? _stamp;
    private int _loadGeneration;

    /// <summary>Every loaded card, in display order.</summary>
    public ResettableCollection<QuickNoteItemViewModel> Items { get; } = [];

    /// <summary>The cards the filter lets through, in display order: what the list shows.</summary>
    public ResettableCollection<QuickNoteItemViewModel> ShownItems { get; } = [];

    public Guid? NoteId { get; private set; }

    /// <summary>Set by the shell: other notes, the clipboard and the status bar. Verbs that need it do nothing without it.</summary>
    public IQuickNoteHost? Host { get; set; }

    /// <summary>
    /// The most cards shown, newest kept. The store already caps the list at <see cref="AppConstants.MAX_QUICK_NOTES_PER_NOTE"/>;
    /// this lowers it for tests only.
    /// </summary>
    internal int MaxShown { get; set; } = AppConstants.MAX_QUICK_NOTES_PER_NOTE;

    /// <summary>The filter's debounced rebuild, for tests to await.</summary>
    internal Task PendingFilter { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The last write queued (see <see cref="EnqueueWriteAsync"/>); it completes when every write queued so far has finished.
    /// Shutdown awaits it, after <see cref="FlushPendingEditsAsync"/>, so nothing is still writing when the store closes;
    /// tests await it too. It faults when that last write failed, which the caller that queued it has already reported.
    /// </summary>
    internal Task PendingWrites => _writeQueue;

    /// <summary>The send started by a pick in <see cref="ActivePicker"/>, for tests to await.</summary>
    internal Task PendingSend { get; private set; } = Task.CompletedTask;

    public bool HasItems => Items.Count > 0;

    public bool IsFiltered => !string.IsNullOrWhiteSpace(Filter);

    public bool HasNoMatches => IsFiltered && HasItems && ShownItems.Count == 0;

    /// <summary>Empty unless the cap hid some: then it says how many are shown of how many there are.</summary>
    public string CountText => TotalCount <= Items.Count
        ? string.Empty
        : string.Create(CultureInfo.InvariantCulture, $"Showing the newest {Items.Count:N0} of {TotalCount:N0}.");

    public bool HasCountText => CountText.Length > 0;

    public bool HasStatus => StatusText.Length > 0;

    public bool HasPendingUndo => PendingUndo is { Count: > 0 };

    public string UndoText => PendingUndo is { } pending
        ? string.Create(CultureInfo.InvariantCulture, $"Deleted {pending.Count:N0}.")
        : string.Empty;

    [ObservableProperty]
    public partial int SelectionCount { get; set; }

    public bool HasSelection => SelectionCount > 0;

    public bool HasMultiSelection => SelectionCount > 1;

    [ObservableProperty]
    public partial string Filter { get; set; } = string.Empty;

    /// <summary>Every quick note of the note, including any past the cap: the count pill and the tab header.</summary>
    [ObservableProperty]
    public partial int TotalCount { get; set; }

    /// <summary>A short message in the panel itself: a refusal, or why a reorder is not possible now.</summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    /// <summary>The cards the last delete removed, as stored, until the next delete or another note loads.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<QuickNote>? PendingUndo { get; set; }

    /// <summary>The inline picker of "Send to note", while it is open.</summary>
    [ObservableProperty]
    public partial NotePickerViewModel? ActivePicker { get; set; }

    /// <summary>
    /// Set by the shell: moves the given quick notes into the editor at the caret. The editor owns
    /// the whole move, text and card removal together, so one Ctrl+Z brings the cards back.
    /// </summary>
    public Func<IReadOnlyList<Guid>, Task>? InsertQuickNotes { get; set; }

    /// <summary>Raised when a new jot arrives for the note on screen, so the view can scroll to it.</summary>
    public event EventHandler<QuickNoteItemViewModel>? CardAdded;

    /// <summary>Raised by <see cref="RequestFocus"/>: the view puts the keyboard on the cards (or the filter when there are none).</summary>
    public event EventHandler? FocusRequested;

    /// <summary>Raised when Escape is pressed on a card with nothing selected: the shell gives the keyboard back to the editor.</summary>
    public event EventHandler? ReturnFocusRequested;

    /// <summary>Asks the view to move the keyboard into the panel; the shell calls it when the panel is opened by key.</summary>
    public void RequestFocus() => FocusRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Asks the shell to move the keyboard back to the editor.</summary>
    public void RequestReturnFocus() => ReturnFocusRequested?.Invoke(this, EventArgs.Empty);

    partial void OnSelectionCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(HasMultiSelection));
    }

    partial void OnTotalCountChanged(int value)
    {
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(HasCountText));
    }

    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(HasStatus));

    partial void OnPendingUndoChanged(IReadOnlyList<QuickNote>? value)
    {
        OnPropertyChanged(nameof(HasPendingUndo));
        OnPropertyChanged(nameof(UndoText));
    }

    partial void OnFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsFiltered));
        _filterCancellation?.Cancel();
        _filterCancellation?.Dispose();
        _filterCancellation = null;

        if (!IsFiltered)
        {
            RebuildShown();
            PendingFilter = Task.CompletedTask;
            return;
        }

        _filterCancellation = new CancellationTokenSource();
        PendingFilter = RebuildShownLaterAsync(_filterCancellation.Token);
    }

    /// <summary>Moves every card's "N min ago" on; the view calls this on a timer.</summary>
    public void RefreshAges()
    {
        foreach (var item in ShownItems)
        {
            item.RaiseAges();
        }
    }

    /// <summary>Stores a jot for a note and shows it, if that note is the one on screen.</summary>
    public async Task<QuickNote?> AddAsync(Guid noteId, string text, CancellationToken cancellationToken = default)
    {
        var trimmed = text.TrimEnd();
        if (trimmed.Length == 0)
        {
            return null;
        }

        QuickNote quickNote = new() { NoteId = noteId, Text = trimmed, CreatedUtc = DateTime.UtcNow };
        await quickNotes.InsertAsync(quickNote, cancellationToken);

        // A reload that ran during the insert may already show it.
        if (NoteId == noteId && FindItem(quickNote.Id) == null)
        {
            // Unpinned and never ordered, so the store lists it last too.
            QuickNoteItemViewModel item = new(quickNote, this);
            Items.Add(item);
            TotalCount++;
            RebuildShown();
            RaiseItemsChanged();
            CardAdded?.Invoke(this, item);
        }

        Log.Info($"QuickNotes - kept - NoteId={noteId} Chars={trimmed.Length}");
        return quickNote;
    }

    /// <summary>Takes back a card the quick-note box just added, only while its text is still what was sent.</summary>
    public async Task<bool> UndoAddAsync(QuickNote quickNote, CancellationToken cancellationToken = default)
    {
        if (!await quickNotes.DeleteIfUnchangedAsync(quickNote.Id, quickNote.Text, cancellationToken))
        {
            Log.Info($"QuickNotes - undo of a sent card refused, it changed or is gone - QuickNoteId={quickNote.Id}");
            return false;
        }

        if (NoteId == quickNote.NoteId && FindItem(quickNote.Id) != null)
        {
            RemoveItems([quickNote.Id]);
        }

        Log.Info($"QuickNotes - sent card taken back - QuickNoteId={quickNote.Id}");
        return true;
    }

    /// <summary>The cards a verb on one card acts on: the ticked ones in tick order when that card is one of several, or just it.</summary>
    public IReadOnlyList<Guid> ResolveDragIds(Guid quickNoteId)
    {
        var item = FindItem(quickNoteId);
        if (item is { IsSelected: true } && SelectionCount > 1)
        {
            return _selectionOrder.Select(selected => selected.Id).ToList();
        }

        return [quickNoteId];
    }

    public string BuildInsertText(IReadOnlyList<Guid> ids) =>
        BuildInsertText(ids.Select(FindItem).Where(item => item != null).Select(item => item!.Text));

    /// <summary>Each jot on its own line, an empty line between them, no trailing whitespace.</summary>
    internal static string BuildInsertText(IEnumerable<string> texts) =>
        string.Join(INSERT_SEPARATOR, texts.Select(text => text.Trim()).Where(text => text.Length > 0));

    /// <summary>The jot models for these ids, in order — captured before removal so undo can restore them.</summary>
    public IReadOnlyList<QuickNote> ModelsFor(IReadOnlyList<Guid> ids)
    {
        var byId = ById();
        return ids.Select(id => byId.GetValueOrDefault(id)).Where(item => item != null).Select(item => item!.Model).ToList();
    }

    /// <summary>The jots went into the note, so the cards go away. Returns what was removed, for undo.</summary>
    public async Task<IReadOnlyList<QuickNote>> RemoveInsertedAsync(IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default)
    {
        var removed = ModelsFor(ids);
        await EnqueueWriteAsync(() => quickNotes.DeleteAsync(ids, cancellationToken));
        RemoveItems(ids);
        Log.Info($"QuickNotes - inserted into note - Count={ids.Count}");
        return removed;
    }

    /// <summary>Ctrl+Z on an insertion: the cards come back, same ids, text, time, pin and place.</summary>
    /// <remarks>Queued behind any earlier remove or restore, so a fast undo/redo/undo lands in the order it was pressed.</remarks>
    public void RestoreForUndo(IReadOnlyList<QuickNote> removed) => _ = ExecuteGuardedAsync(
        () => EnqueueWriteAsync(
            async () =>
            {
                // Remembered in queue order, so the redo that follows checks against exactly what this put back.
                foreach (var quickNote in removed)
                {
                    _restoredForRedo[quickNote.Id] = quickNote;
                }

                await quickNotes.InsertManyAsync(removed, CancellationToken.None);
                if (NoteId is { } noteId && removed.Any(quickNote => quickNote.NoteId == noteId))
                {
                    await ReloadInPlaceAsync(noteId, _loadGeneration, CancellationToken.None);
                }

                Log.Info($"QuickNotes - restored by undo - Count={removed.Count}");
            }),
        nameof(RestoreForUndo));

    /// <summary>Ctrl+Y after that: the cards go again, except one edited since the undo, which is kept.</summary>
    public void RemoveForRedo(IReadOnlyList<Guid> ids) => _ = ExecuteGuardedAsync(
        () => EnqueueWriteAsync(
            async () =>
            {
                List<QuickNote> expected = new(ids.Count);
                foreach (var id in ids)
                {
                    if (_restoredForRedo.Remove(id, out var restored))
                    {
                        expected.Add(restored);
                    }
                }

                var deleted = await quickNotes.DeleteManyIfUnchangedAsync(expected, CancellationToken.None);
                RemoveItems(deleted);
                if (deleted.Count < ids.Count)
                {
                    StatusText = REDO_KEPT_MESSAGE;
                }

                Log.Info($"QuickNotes - removed by redo - Count={deleted.Count} Kept={ids.Count - deleted.Count}");
            }),
        nameof(RemoveForRedo));

    public Task InsertQuickNoteAsync(Guid quickNoteId) => ExecuteGuardedAsync(
        () => InsertCoreAsync(ResolveDragIds(quickNoteId)),
        nameof(InsertQuickNoteAsync));

    public Task DeleteQuickNoteAsync(Guid quickNoteId) => ExecuteGuardedAsync(
        () => DeleteCoreAsync(ResolveDragIds(quickNoteId)),
        nameof(DeleteQuickNoteAsync));

    public Task CopyQuickNoteAsync(Guid quickNoteId) => ExecuteGuardedAsync(
        async () =>
        {
            if (Host is not { } host)
            {
                WarnHostMissing(nameof(CopyQuickNoteAsync));
                return;
            }

            var ids = ResolveDragIds(quickNoteId);
            var text = BuildInsertText(ids);
            if (text.Length == 0)
            {
                return;
            }

            await host.CopyTextAsync(text);
            host.ShowStatus(COPIED_MESSAGE);
            Log.Info($"QuickNotes - copied - Count={ids.Count} Chars={text.Length}");
        },
        nameof(CopyQuickNoteAsync));

    [RelayCommand]
    private Task InsertSelectedAsync() => ExecuteGuardedAsync(
        () => InsertCoreAsync(_selectionOrder.Select(item => item.Id).ToList()),
        nameof(InsertSelectedAsync));

    [RelayCommand]
    private Task DeleteSelectedAsync() => ExecuteGuardedAsync(
        () => DeleteCoreAsync(_selectionOrder.Select(item => item.Id).ToList()),
        nameof(DeleteSelectedAsync));

    [RelayCommand]
    private Task UndoDeleteAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (PendingUndo is not { Count: > 0 } pending || NoteId is not { } noteId)
            {
                return;
            }

            PendingUndo = null;
            try
            {
                // All seven columns go back, so the id, pin and place return with the text; all or none.
                await EnqueueWriteAsync(() => quickNotes.InsertManyAsync(pending, CancellationToken.None));
            }
            catch (DataStoreException exception)
            {
                Log.Warn($"QuickNotes - undo of a delete failed - NoteId={noteId} Count={pending.Count} Error={exception.Failure}");
                StatusText = UNDO_FAILED_MESSAGE;
                return;
            }

            await ReloadInPlaceAsync(noteId, _loadGeneration, CancellationToken.None);
            Log.Info($"QuickNotes - delete undone - NoteId={noteId} Count={pending.Count}");
        },
        nameof(UndoDeleteAsync));

    /// <summary>Runs <paramref name="write"/> after every write queued before it, in the order they were queued.</summary>
    /// <remarks>
    /// A chain rather than a lock: it keeps issue order by construction. The earlier write's own caller observes its
    /// failure; <see cref="Task.WhenAny(Task[])"/> only waits for it to finish, so one failure does not stop the queue.
    /// </remarks>
    private Task EnqueueWriteAsync(Func<Task> write)
    {
        var queued = RunAfterAsync(_writeQueue, write);
        _writeQueue = queued;
        return queued;
    }

    private static async Task RunAfterAsync(Task previous, Func<Task> write)
    {
        await Task.WhenAny(previous);
        await write();
    }

    private async Task DeleteCoreAsync(IReadOnlyList<Guid> ids)
    {
        var removed = ModelsFor(ids);
        if (removed.Count == 0)
        {
            return;
        }

        StatusText = string.Empty;
        await EnqueueWriteAsync(() => quickNotes.DeleteAsync(ids, CancellationToken.None));
        RemoveItems(ids);
        PendingUndo = removed;
        Log.Info($"QuickNotes - deleted - Count={removed.Count}");
    }

    private Task InsertCoreAsync(IReadOnlyList<Guid> ids)
    {
        var insert = InsertQuickNotes;
        return ids.Count == 0 || insert == null ? Task.CompletedTask : insert(ids);
    }

    private void RemoveItems(IReadOnlyList<Guid> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        // One pass per list, from the back: Select all + Delete on 5,000 cards must not be a lookup per card.
        HashSet<Guid> gone = [.. ids];
        var removed = RemoveWhere(Items, gone);
        RemoveWhere(ShownItems, gone);
        _selectionOrder.RemoveAll(item => gone.Contains(item.Id));

        TotalCount = Math.Max(0, TotalCount - removed);
        SelectionCount = _selectionOrder.Count;
        RaiseItemsChanged();
    }

    private void RaiseItemsChanged()
    {
        OnPropertyChanged(nameof(HasItems));
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(HasCountText));
        OnPropertyChanged(nameof(HasNoMatches));
    }

    /// <summary>Removes the cards with these ids; when that empties the list, as one Reset.</summary>
    private static int RemoveWhere(ResettableCollection<QuickNoteItemViewModel> list, HashSet<Guid> ids)
    {
        if (list.Count > 0 && list.All(item => ids.Contains(item.Id)))
        {
            var count = list.Count;
            list.ReplaceAll([]);
            return count;
        }

        var removed = 0;
        for (var index = list.Count - 1; index >= 0; index--)
        {
            if (ids.Contains(list[index].Id))
            {
                list.RemoveAt(index);
                removed++;
            }
        }

        return removed;
    }

    private QuickNoteItemViewModel? FindItem(Guid id) => Items.FirstOrDefault(item => item.Id == id);

    /// <summary>The loaded cards by id. Tolerates a duplicate (the first wins, as <see cref="FindItem"/> does); the next reload drops it.</summary>
    private Dictionary<Guid, QuickNoteItemViewModel> ById()
    {
        Dictionary<Guid, QuickNoteItemViewModel> byId = new(Items.Count);
        foreach (var item in Items)
        {
            byId.TryAdd(item.Id, item);
        }

        return byId;
    }
}
