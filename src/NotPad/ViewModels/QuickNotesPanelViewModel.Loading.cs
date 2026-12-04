using System.Collections.ObjectModel;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;

namespace NotPad.ViewModels;

internal sealed partial class QuickNotesPanelViewModel
{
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
}
