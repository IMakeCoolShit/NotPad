namespace NotPad.ViewModels;

internal sealed partial class QuickNotesPanelViewModel
{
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
}
