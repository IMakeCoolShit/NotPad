using System.Collections.ObjectModel;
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
/// Selection order is remembered. When several cards go in together (insert, copy, send) they land
/// in the order they were ticked, each on its own line with an empty line between, which is what
/// lets a person pick three jots out of ten and have them read as a list in the order they chose.
/// </para>
/// <para>
/// <see cref="Items"/> holds every loaded card in display order (pinned, then manual order, then time);
/// <see cref="ShownItems"/> is what the filter lets through, and is what the list binds to. Both are
/// edited in place rather than rebuilt, so a refresh keeps the card objects, their selection and the
/// focused container. A reorder stores the order of the loaded cards, never a filtered subset, and writes only the
/// cards whose place changed.
/// </para>
/// <para>
/// <b>Every write that a later one could overtake goes through one queue</b> (<see cref="EnqueueWriteAsync"/>): the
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

    public async Task LoadAsync(Guid? noteId, CancellationToken cancellationToken = default)
    {
        // Fast tab switching overlaps loads; only the newest may fill the panel, or one note's jots
        // would show (and insert) under another.
        var generation = ++_loadGeneration;
        SaveAbandonedEdits();
        if (noteId != NoteId)
        {
            PendingUndo = null;
            CloseActivePicker();
            Filter = string.Empty;
        }

        NoteId = noteId;
        _stamp = null;
        StatusText = string.Empty;
        Items.ReplaceAll([]);
        ShownItems.ReplaceAll([]);
        _selectionOrder.Clear();
        SelectionCount = 0;
        TotalCount = 0;

        if (noteId != null)
        {
            var (listed, total, stamp) = await ReadAsync(noteId.Value, cancellationToken);
            if (generation != _loadGeneration)
            {
                return;
            }

            _stamp = stamp;
            TotalCount = total;

            // One Reset rather than one Add per card: a full note is 5,000 of them.
            Items.ReplaceAll(listed.Select(quickNote => new QuickNoteItemViewModel(quickNote, this)));
        }

        RebuildShown();
        RaiseItemsChanged();
    }

    /// <summary>
    /// Reloads only when the note's quick notes changed since the panel last looked (another writer, such as MCP), and
    /// then edits the cards in place: the same card objects stay, with their selection, and a card in edit is left alone.
    /// </summary>
    /// <remarks>
    /// The stamp sees adds, deletes, edits and pins. A reorder made elsewhere is not in it; only this panel reorders,
    /// so that costs nothing today, and the next load picks it up anyway.
    /// </remarks>
    public async Task RefreshIfChangedAsync(CancellationToken cancellationToken = default)
    {
        if (NoteId is not { } noteId)
        {
            return;
        }

        var generation = _loadGeneration;
        var stamp = await quickNotes.GetStampAsync(noteId, cancellationToken);
        if (generation != _loadGeneration || stamp == _stamp)
        {
            return;
        }

        await ReloadInPlaceAsync(noteId, generation, cancellationToken);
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

    public Task EditQuickNoteAsync(Guid quickNoteId, string text) => ExecuteGuardedAsync(
        () => EditCoreAsync(quickNoteId, text),
        nameof(EditQuickNoteAsync));

    /// <summary>
    /// Saves every card still in edit, as Enter would: before the app exits or hides to the tray. The saves run through the
    /// write queue, and the returned task completes when they are done. It never throws.
    /// </summary>
    /// <param name="quiet">
    /// True while the app is closing: a failure is only logged, with no dialog over a window that is going away.
    /// False reports it like any other failed edit.
    /// </param>
    public Task FlushPendingEditsAsync(bool quiet) =>
        Task.WhenAll(
            Items.Where(item => item.IsEditing)
                .ToList()
                .Select(item => quiet ? SaveEditQuietlyAsync(item.Id, item.EditText) : EditQuickNoteAsync(item.Id, item.EditText)));

    private async Task EditCoreAsync(Guid quickNoteId, string text)
    {
        var item = FindItem(quickNoteId);
        if (item == null || NoteId is not { } noteId)
        {
            return;
        }

        // A second Enter while the first save runs would compare against the old text and report a false conflict.
        if (!_savingEdits.Add(quickNoteId))
        {
            return;
        }

        try
        {
            await SaveEditAsync(item, noteId, text);
        }
        finally
        {
            _savingEdits.Remove(quickNoteId);
        }
    }

    // A shutdown boundary, like ExecuteGuardedAsync but with no UI: the failure is logged with the card's id, and the
    // shutdown goes on. Nothing else can be done with it while the app is closing.
    private async Task SaveEditQuietlyAsync(Guid quickNoteId, string text)
    {
        try
        {
            await EditCoreAsync(quickNoteId, text);
        }
        catch (Exception exception)
        {
            Log.Error($"QuickNotes - an edit could not be saved while closing - QuickNoteId={quickNoteId}", exception);
        }
    }

    private async Task SaveEditAsync(QuickNoteItemViewModel item, Guid noteId, string text)
    {
        var trimmed = text.TrimEnd();
        if (trimmed.Length == 0)
        {
            StatusText = EMPTY_EDIT_MESSAGE;
            return;
        }

        StatusText = string.Empty;
        if (string.Equals(trimmed, item.Text, StringComparison.Ordinal))
        {
            item.CancelEditCommand.Execute(null);
            return;
        }

        var editedUtc = DateTime.UtcNow;
        var expectedText = item.Text;
        var saved = false;
        await EnqueueWriteAsync(
            async () => saved = await quickNotes.UpdateTextAsync(item.Id, expectedText, trimmed, editedUtc, CancellationToken.None));
        if (!saved)
        {
            // The card changed or went elsewhere (MCP, another path). The user's words are not thrown away: they
            // become a new card, and the list shows the latest of the old one. Leave edit first, since a refresh
            // never overwrites a card in edit.
            item.CancelEditCommand.Execute(null);
            await AddAsync(noteId, trimmed, CancellationToken.None);
            await ReloadInPlaceAsync(noteId, _loadGeneration, CancellationToken.None);
            StatusText = EDIT_KEPT_AS_NEW_MESSAGE;
            Log.Info($"QuickNotes - edit refused, the card changed elsewhere; kept as a new card - QuickNoteId={item.Id}");
            return;
        }

        var updated = Copy(item.Model);
        updated.Text = trimmed;
        updated.UpdatedUtc = editedUtc;
        item.Apply(updated);
        item.CancelEditCommand.Execute(null);
        RebuildShown();
        Log.Info($"QuickNotes - edited - QuickNoteId={item.Id} Chars={trimmed.Length}");
    }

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

    public Task TogglePinAsync(Guid quickNoteId) => ExecuteGuardedAsync(
        async () =>
        {
            var item = FindItem(quickNoteId);
            if (item == null || NoteId is not { } noteId)
            {
                return;
            }

            StatusText = string.Empty;

            // The state is read when the queued write runs, after any earlier toggle of this card was applied, so two quick
            // presses pin and unpin rather than pinning twice.
            var pinned = false;
            await EnqueueWriteAsync(
                async () =>
                {
                    pinned = !item.IsPinned;
                    await quickNotes.SetPinnedAsync(quickNoteId, pinned, CancellationToken.None);
                    var updated = Copy(item.Model);
                    updated.IsPinned = pinned;
                    item.Apply(updated);
                });

            // Another note may have loaded, or a refresh dropped the card, while the write waited in the queue.
            if (NoteId != noteId || !Items.Contains(item))
            {
                return;
            }

            // A pinned card goes to the end of the pinned group, an unpinned one to the start of the rest: both are the
            // index just past the other pinned cards. The whole order is then stored, so a reload agrees.
            var target = Items.Count(other => other.IsPinned && !ReferenceEquals(other, item));
            Items.Move(Items.IndexOf(item), target);
            RebuildShown();
            await PersistOrderAsync(noteId);
            Log.Info($"QuickNotes - pinned - QuickNoteId={quickNoteId} Pinned={pinned}");
        },
        nameof(TogglePinAsync));

    public Task MoveAsync(Guid quickNoteId, int step) => ExecuteGuardedAsync(
        async () =>
        {
            var item = FindItem(quickNoteId);
            if (item == null || NoteId is not { } noteId || !CanReorder())
            {
                return;
            }

            var index = Items.IndexOf(item);
            var target = index + step;
            if (target < 0 || target >= Items.Count || Items[target].IsPinned != item.IsPinned)
            {
                return;
            }

            Items.Move(index, target);
            RebuildShown();
            await PersistOrderAsync(noteId);
        },
        nameof(MoveAsync));

    /// <summary>A card dropped on another: it takes that card's place, within the same group.</summary>
    public Task MoveToIndexAsync(Guid quickNoteId, Guid targetId) => ExecuteGuardedAsync(
        async () =>
        {
            var item = FindItem(quickNoteId);
            var target = FindItem(targetId);
            if (item == null || target == null || ReferenceEquals(item, target) || NoteId is not { } noteId || !CanReorder())
            {
                return;
            }

            if (item.IsPinned != target.IsPinned)
            {
                StatusText = CROSS_GROUP_MESSAGE;
                return;
            }

            Items.Move(Items.IndexOf(item), Items.IndexOf(target));
            RebuildShown();
            await PersistOrderAsync(noteId);
        },
        nameof(MoveToIndexAsync));

    public Task SendToNoteAsync(Guid quickNoteId) => ExecuteGuardedAsync(
        async () =>
        {
            if (Host is not { } host)
            {
                WarnHostMissing(nameof(SendToNoteAsync));
                return;
            }

            StatusText = string.Empty;
            CloseActivePicker();
            _sendIds = ResolveDragIds(quickNoteId);

            var picker = host.CreatePicker();
            picker.Picked += OnPickerPicked;
            picker.Cancelled += OnPickerCancelled;
            ActivePicker = picker;

            // No fixed rows: the panel's cards already sit beside a note, so the query does the choosing.
            await picker.OpenAsync([]);
        },
        nameof(SendToNoteAsync));

    public Task MoveToNewNoteAsync(Guid quickNoteId) => ExecuteGuardedAsync(
        async () =>
        {
            if (Host is not { } host)
            {
                WarnHostMissing(nameof(MoveToNewNoteAsync));
                return;
            }

            var ids = ResolveDragIds(quickNoteId);
            var text = BuildInsertText(ids);
            if (text.Length == 0)
            {
                return;
            }

            var noteId = await host.CreateNoteAsync(text, CancellationToken.None);
            await quickNotes.DeleteAsync(ids, CancellationToken.None);
            RemoveItems(ids);
            Log.Info($"QuickNotes - moved to a new note - NoteId={noteId} Count={ids.Count}");
            await host.OpenNoteAsync(noteId);
        },
        nameof(MoveToNewNoteAsync));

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

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in ShownItems)
        {
            if (!item.IsSelected)
            {
                item.IsSelected = true;
                _selectionOrder.Add(item);
            }
        }

        SelectionCount = _selectionOrder.Count;
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var item in Items)
        {
            item.IsSelected = false;
        }

        _selectionOrder.Clear();
        SelectionCount = 0;
    }

    [RelayCommand]
    private void ClearFilter() => Filter = string.Empty;

    public void SelectOnly(QuickNoteItemViewModel item)
    {
        foreach (var other in Items)
        {
            other.IsSelected = ReferenceEquals(other, item);
        }

        _selectionOrder.Clear();
        _selectionOrder.Add(item);
        SelectionCount = 1;
    }

    public void ToggleSelection(QuickNoteItemViewModel item)
    {
        item.IsSelected = !item.IsSelected;
        if (item.IsSelected)
        {
            _selectionOrder.Add(item);
        }
        else
        {
            _selectionOrder.Remove(item);
        }

        SelectionCount = _selectionOrder.Count;
    }

    public void SelectRangeTo(QuickNoteItemViewModel item)
    {
        var anchor = _selectionOrder.Count > 0 ? _selectionOrder[^1] : item;
        var from = ShownItems.IndexOf(anchor);
        var to = ShownItems.IndexOf(item);
        if (from < 0 || to < 0)
        {
            SelectOnly(item);
            return;
        }

        var step = to >= from ? 1 : -1;
        for (var index = from; index != to + step; index += step)
        {
            var candidate = ShownItems[index];
            if (!candidate.IsSelected)
            {
                candidate.IsSelected = true;
                _selectionOrder.Add(candidate);
            }
        }

        SelectionCount = _selectionOrder.Count;
    }

    public void ReportDragFailure(Exception exception) =>
        Log.Warn($"QuickNotes - A drag could not start. Reason={exception.Message}");

    /// <summary>Puts <paramref name="target"/> into the order <paramref name="desired"/>, moving rather than replacing what is already there.</summary>
    /// <remarks>
    /// Unwanted items are removed first, from the back: a delete or a narrowing filter then costs one Remove each and no
    /// Moves. Moving first would bubble each unwanted item to the end, one Move per item after it.
    /// </remarks>
    internal static void SyncCollection<T>(ObservableCollection<T> target, IReadOnlyList<T> desired)
        where T : class
    {
        HashSet<T> keep = new(desired, ReferenceEqualityComparer.Instance);
        for (var index = target.Count - 1; index >= 0; index--)
        {
            if (!keep.Contains(target[index]))
            {
                target.RemoveAt(index);
            }
        }

        HashSet<T> present = new(target, ReferenceEqualityComparer.Instance);
        for (var index = 0; index < desired.Count; index++)
        {
            var wanted = desired[index];
            if (index < target.Count && ReferenceEquals(target[index], wanted))
            {
                continue;
            }

            if (present.Add(wanted))
            {
                target.Insert(index, wanted);
            }
            else
            {
                target.Move(target.IndexOf(wanted), index);
            }
        }

        // Everything wanted now sits at the front; anything past it was a duplicate in the target.
        while (target.Count > desired.Count)
        {
            target.RemoveAt(target.Count - 1);
        }
    }

    private static QuickNote Copy(QuickNote quickNote) => new()
    {
        Id = quickNote.Id,
        NoteId = quickNote.NoteId,
        Text = quickNote.Text,
        CreatedUtc = quickNote.CreatedUtc,
        IsPinned = quickNote.IsPinned,
        SortOrder = quickNote.SortOrder,
        UpdatedUtc = quickNote.UpdatedUtc
    };

    private static bool IsSameRow(QuickNote shown, QuickNote stored) =>
        string.Equals(shown.Text, stored.Text, StringComparison.Ordinal)
        && shown.IsPinned == stored.IsPinned
        && shown.UpdatedUtc == stored.UpdatedUtc;

    private async Task<(IReadOnlyList<QuickNote> Listed, int Total, QuickNoteStamp Stamp)> ReadAsync(
        Guid noteId, CancellationToken cancellationToken)
    {
        // The stamp is read first: a change landing between the reads leaves it older than the list, so the next
        // refresh looks again rather than missing it.
        var stamp = await quickNotes.GetStampAsync(noteId, cancellationToken);
        var listed = await quickNotes.ListForNoteAsync(noteId, cancellationToken);
        var total = await quickNotes.CountForNoteAsync(noteId, cancellationToken);

        if (listed.Count > MaxShown)
        {
            var newest = listed
                .OrderByDescending(quickNote => quickNote.CreatedUtc)
                .Take(MaxShown)
                .Select(quickNote => quickNote.Id)
                .ToHashSet();
            listed = listed.Where(quickNote => newest.Contains(quickNote.Id)).ToList();
        }

        return (listed, total, stamp);
    }

    private async Task ReloadInPlaceAsync(Guid noteId, int generation, CancellationToken cancellationToken)
    {
        var (listed, total, stamp) = await ReadAsync(noteId, cancellationToken);
        if (generation != _loadGeneration || NoteId != noteId)
        {
            return;
        }

        _stamp = stamp;
        var existing = ById();
        List<QuickNoteItemViewModel> desired = new(listed.Count);
        foreach (var quickNote in listed)
        {
            if (!existing.TryGetValue(quickNote.Id, out var item))
            {
                desired.Add(new QuickNoteItemViewModel(quickNote, this));
                continue;
            }

            // A card in edit keeps what the user is typing over; its save is conditional on the old text anyway.
            if (!item.IsEditing && !IsSameRow(item.Model, quickNote))
            {
                item.Apply(quickNote);
            }
            else
            {
                item.Model.SortOrder = quickNote.SortOrder;
            }

            desired.Add(item);
        }

        SyncCollection(Items, desired);

        var kept = desired.ToHashSet();
        _selectionOrder.RemoveAll(item => !kept.Contains(item));
        SelectionCount = _selectionOrder.Count;
        TotalCount = total;
        RebuildShown();
        RaiseItemsChanged();
    }

    private async Task RebuildShownLaterAsync(CancellationToken cancellationToken)
    {
        // Not cancelled through the delay: a newer keystroke only marks this one stale, so nothing throws.
        await Task.Delay(AppConstants.QUICK_NOTES_FILTER_DEBOUNCE_MS, CancellationToken.None);
        if (!cancellationToken.IsCancellationRequested)
        {
            RebuildShown();
        }
    }

    private void RebuildShown()
    {
        var filter = Filter.Trim();
        if (filter.Length == 0)
        {
            SyncShown(Items);
        }
        else
        {
            var matches = Items.Where(item => item.Text.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
            SyncShown(matches);

            // A hidden card must not ride along with a delete or insert the user can't see.
            var shown = matches.ToHashSet();
            foreach (var hidden in _selectionOrder.Where(item => !shown.Contains(item)).ToList())
            {
                hidden.IsSelected = false;
                _selectionOrder.Remove(hidden);
            }

            SelectionCount = _selectionOrder.Count;
        }

        OnPropertyChanged(nameof(HasNoMatches));
    }

    /// <summary>One Reset when the list fills from empty or empties; otherwise edited in place, keeping the focused container.</summary>
    private void SyncShown(IReadOnlyList<QuickNoteItemViewModel> desired)
    {
        if (ShownItems.Count == 0 || desired.Count == 0)
        {
            if (ShownItems.Count != 0 || desired.Count != 0)
            {
                ShownItems.ReplaceAll(desired);
            }

            return;
        }

        SyncCollection(ShownItems, desired);
    }

    private bool CanReorder()
    {
        if (!IsFiltered)
        {
            return true;
        }

        StatusText = FILTERED_REORDER_MESSAGE;
        return false;
    }

    /// <summary>Stores the on-screen order (D11), coalesced: moves made while a write is queued ride on that one write.</summary>
    /// <remarks>
    /// The queued write reads <see cref="Items"/> when it runs, not when it was asked for, so the last write always stores
    /// the latest order and a held Alt+Down costs a handful of writes rather than one per key repeat.
    /// </remarks>
    private Task PersistOrderAsync(Guid noteId)
    {
        if (_orderWriteQueued)
        {
            return _queuedOrderWrite;
        }

        // Set before queuing: when the queue is idle the write starts (and clears the flag) synchronously.
        _orderWriteQueued = true;
        _queuedOrderWrite = EnqueueWriteAsync(() => WriteOrderAsync(noteId));
        return _queuedOrderWrite;
    }

    /// <summary>Writes the sort order of the loaded cards whose stored place differs from their place on screen.</summary>
    private async Task WriteOrderAsync(Guid noteId)
    {
        _orderWriteQueued = false;
        if (NoteId != noteId)
        {
            return;   // another note is loaded; its cards are not this order
        }

        List<KeyValuePair<Guid, int>> changed = [];
        for (var index = 0; index < Items.Count; index++)
        {
            // A card never ordered (null) differs too, so it gets its number and follows the order after a reload.
            if (Items[index].Model.SortOrder != index + 1)
            {
                changed.Add(new KeyValuePair<Guid, int>(Items[index].Id, index + 1));
            }
        }

        if (changed.Count == 0)
        {
            return;
        }

        await quickNotes.SetSortOrdersAsync(noteId, changed, CancellationToken.None);
        var byId = ById();
        foreach (var (id, sortOrder) in changed)
        {
            if (byId.TryGetValue(id, out var item))
            {
                item.Model.SortOrder = sortOrder;
            }
        }

        Log.Info($"QuickNotes - reordered - NoteId={noteId} Changed={changed.Count}");
    }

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

    /// <summary>A card left in edit when another note loads: its text is saved, or kept as a new card if the card changed.</summary>
    private void SaveAbandonedEdits()
    {
        // A card whose Enter save is running is left to it; saving it here too would duplicate it as a "kept" card.
        foreach (var item in Items.Where(item => item.IsEditing && !_savingEdits.Contains(item.Id)).ToList())
        {
            var model = item.Model;
            var trimmed = item.EditText.TrimEnd();
            if (trimmed.Length == 0 || string.Equals(trimmed, model.Text, StringComparison.Ordinal))
            {
                continue;
            }

            _ = ExecuteGuardedAsync(
                () => EnqueueWriteAsync(
                    async () =>
                    {
                        var now = DateTime.UtcNow;
                        if (await quickNotes.UpdateTextAsync(model.Id, model.Text, trimmed, now, CancellationToken.None))
                        {
                            Log.Info($"QuickNotes - edit saved on leaving the note - QuickNoteId={model.Id} Chars={trimmed.Length}");
                            return;
                        }

                        QuickNote kept = new() { NoteId = model.NoteId, Text = trimmed, CreatedUtc = now };
                        await quickNotes.InsertAsync(kept, CancellationToken.None);
                        Log.Info($"QuickNotes - edit kept as a new card on leaving the note - QuickNoteId={kept.Id} Chars={trimmed.Length}");
                    }),
                nameof(SaveAbandonedEdits));
        }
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

    private void OnPickerPicked(object? sender, NotePickerItemViewModel picked)
    {
        var ids = _sendIds;
        CloseActivePicker();
        if (picked.NoteId is { } target)
        {
            PendingSend = ExecuteGuardedAsync(() => SendCoreAsync(ids, target), nameof(SendToNoteAsync));
        }
    }

    private void OnPickerCancelled(object? sender, EventArgs e) => CloseActivePicker();

    private async Task SendCoreAsync(IReadOnlyList<Guid> ids, Guid targetNoteId)
    {
        var text = BuildInsertText(ids);
        if (Host is not { } host || text.Length == 0)
        {
            return;
        }

        var receipt = await host.AppendToNoteAsync(targetNoteId, text, CancellationToken.None);
        if (receipt.Outcome is not (NoteWriteOutcome.AppendedToTab or NoteWriteOutcome.AppendedToStore))
        {
            StatusText = receipt.Outcome switch
            {
                NoteWriteOutcome.NoteMissing => SEND_NOTE_MISSING_MESSAGE,
                NoteWriteOutcome.NotAppendable => SEND_NOT_APPENDABLE_MESSAGE,
                _ => SEND_FAILED_MESSAGE
            };
            Log.Warn($"QuickNotes - send to note refused - NoteId={targetNoteId} Outcome={receipt.Outcome}");
            return;
        }

        await quickNotes.DeleteAsync(ids, CancellationToken.None);
        RemoveItems(ids);
        host.ShowStatus(SENT_MESSAGE);
        Log.Info($"QuickNotes - sent to note - NoteId={targetNoteId} Count={ids.Count} Outcome={receipt.Outcome}");
    }

    private void CloseActivePicker()
    {
        if (ActivePicker is not { } picker)
        {
            return;
        }

        // Unhooked before it is cancelled, so its Cancelled event does not come back here.
        picker.Picked -= OnPickerPicked;
        picker.Cancelled -= OnPickerCancelled;
        ActivePicker = null;
        if (picker.IsOpen)
        {
            picker.CancelCommand.Execute(null);
        }
    }

    private void WarnHostMissing(string operation) =>
        Log.Warn($"QuickNotes - host not attached, nothing done - Operation={operation}");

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
