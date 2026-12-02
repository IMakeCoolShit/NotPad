using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>The quick notes table: short captures parked beside a note.</summary>
internal interface IQuickNoteRepository
{
    /// <summary>
    /// The newest <see cref="AppConstants.MAX_QUICK_NOTES_PER_NOTE"/>, in display order: pinned first, then any manual
    /// order, then oldest first. <see cref="CountForNoteAsync"/> tells whether any were left out.
    /// </summary>
    public Task<IReadOnlyList<QuickNote>> ListForNoteAsync(Guid noteId, CancellationToken cancellationToken = default);

    /// <summary>Every quick note of a note, including those past the list cap.</summary>
    public Task<int> CountForNoteAsync(Guid noteId, CancellationToken cancellationToken = default);

    /// <summary>A fingerprint of the note's quick notes, for noticing changes made by another writer.</summary>
    public Task<QuickNoteStamp> GetStampAsync(Guid noteId, CancellationToken cancellationToken = default);

    public Task InsertAsync(QuickNote quickNote, CancellationToken cancellationToken = default);

    /// <summary>Inserts several quick notes (an undo bringing them back), all or none. An id already stored is skipped.</summary>
    public Task InsertManyAsync(IReadOnlyCollection<QuickNote> quickNotes, CancellationToken cancellationToken = default);

    /// <summary>Replaces the text only while it is still <paramref name="expectedText"/>; false when it changed or is gone.</summary>
    public Task<bool> UpdateTextAsync(
        Guid id,
        string expectedText,
        string text,
        DateTime updatedUtc,
        CancellationToken cancellationToken = default);

    /// <summary>Pins or unpins one quick note. An id that no longer exists is not an error.</summary>
    public Task SetPinnedAsync(Guid id, bool isPinned, CancellationToken cancellationToken = default);

    /// <summary>Stores the manual order of a note's quick notes, given in display order. Ids of other notes are ignored.</summary>
    public Task SetOrderAsync(Guid noteId, IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default);

    /// <summary>Stores the given sort orders only, all or none: a move rewrites just the cards whose place changed.</summary>
    public Task SetSortOrdersAsync(
        Guid noteId,
        IReadOnlyCollection<KeyValuePair<Guid, int>> sortOrders,
        CancellationToken cancellationToken = default);

    /// <summary>Removes the given quick notes, all or none. Ids that no longer exist are not an error.</summary>
    public Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default);

    /// <summary>Removes one quick note only while its text is still <paramref name="expectedText"/>; false otherwise.</summary>
    public Task<bool> DeleteIfUnchangedAsync(Guid id, string expectedText, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes each quick note only while its text is still the given one, all in one transaction. Returns the ids removed;
    /// a card edited or deleted since is left as it is.
    /// </summary>
    public Task<IReadOnlyList<Guid>> DeleteManyIfUnchangedAsync(
        IReadOnlyCollection<QuickNote> expected,
        CancellationToken cancellationToken = default);

    public Task DeleteForNoteAsync(Guid noteId, CancellationToken cancellationToken = default);
}
