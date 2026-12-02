using Microsoft.EntityFrameworkCore;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>Entity Framework queries over the <c>quick_notes</c> table.</summary>
/// <remarks>
/// <para>
/// Every conditional write is one <c>ExecuteUpdate</c> or <c>ExecuteDelete</c> whose condition carries the expectation
/// (the text still being what the panel showed, the card still belonging to the note) and whose affected-row count is
/// the answer, so no other writer can slip between a check and its write.
/// </para>
/// <para>
/// Every method runs on a thread-pool thread through <see cref="NotPadDbContextFactory.ExecuteAsync{T}"/>, which is where
/// the provider exception is translated as well.
/// </para>
/// </remarks>
internal sealed class QuickNoteRepository(NotPadDbContextFactory connectionFactory) : IQuickNoteRepository
{
    public Task<IReadOnlyList<QuickNote>> ListForNoteAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlyList<QuickNote>>(
            async (context, token) =>
            {
                // The Take keeps the newest rows so the cap never hides the latest jots; the ordering after it runs as an
                // outer query that puts them in display order. rowid is not part of the model, so the id breaks ties.
                return await context.QuickNotes
                    .Where(quickNote => quickNote.NoteId == noteId)
                    .OrderByDescending(quickNote => quickNote.CreatedUtc)
                    .ThenByDescending(quickNote => quickNote.Id)
                    .Take(AppConstants.MAX_QUICK_NOTES_PER_NOTE)
                    .OrderByDescending(quickNote => quickNote.IsPinned)
                    .ThenBy(quickNote => quickNote.SortOrder == null)
                    .ThenBy(quickNote => quickNote.SortOrder)
                    .ThenBy(quickNote => quickNote.CreatedUtc)
                    .ThenBy(quickNote => quickNote.Id)
                    .Select(quickNote => ToModel(quickNote))
                    .ToListAsync(token);
            },
            cancellationToken);

    public Task<int> CountForNoteAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.QuickNotes.CountAsync(quickNote => quickNote.NoteId == noteId, token),
            cancellationToken);

    public Task<QuickNoteStamp> GetStampAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                // Grouped by the one note, so the aggregates come back as a single row, or as none when it has no quick notes.
                // rowid is not part of the model, so the summed text lengths take the place of the summed rowids: they move
                // on any insert or delete of a card, and MaxCreatedUtc still catches a replacement that happens to balance.
                var aggregate = await context.QuickNotes
                    .Where(quickNote => quickNote.NoteId == noteId)
                    .GroupBy(quickNote => quickNote.NoteId)
                    .Select(group => new
                    {
                        Count = group.Count(),
                        TextLengthSum = group.Sum(quickNote => (long)quickNote.Text.Length),
                        MaxUpdatedUtc = group.Max(quickNote => quickNote.UpdatedUtc),
                        PinnedCount = group.Count(quickNote => quickNote.IsPinned),
                        MaxCreatedUtc = group.Max(quickNote => quickNote.CreatedUtc)
                    })
                    .FirstOrDefaultAsync(token);

                return aggregate == null
                    ? new QuickNoteStamp(0, 0, string.Empty, 0, string.Empty)
                    : new QuickNoteStamp(
                        aggregate.Count,
                        aggregate.TextLengthSum,
                        ToStoredText(aggregate.MaxUpdatedUtc),
                        aggregate.PinnedCount,
                        ToStoredText(aggregate.MaxCreatedUtc));
            },
            cancellationToken);

    public Task InsertAsync(QuickNote quickNote, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => InsertMissingAsync(context, [quickNote], token),
            cancellationToken);

    public Task InsertManyAsync(IReadOnlyCollection<QuickNote> quickNotes, CancellationToken cancellationToken = default)
    {
        if (quickNotes.Count == 0)
        {
            return Task.CompletedTask;
        }

        // All or none: an undo that restores half a selection (the note was deleted meanwhile, the disk filled)
        // would be harder to understand than one that says it failed.
        return connectionFactory.ExecuteAsync(
            (context, token) => InsertMissingAsync(context, quickNotes, token),
            cancellationToken);
    }

    public Task<bool> UpdateTextAsync(
        Guid id,
        string expectedText,
        string text,
        DateTime updatedUtc,
        CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
                await context.QuickNotes
                    .Where(quickNote => quickNote.Id == id && quickNote.Text == expectedText)
                    .ExecuteUpdateAsync(
                        setters => setters
                            .SetProperty(quickNote => quickNote.Text, text)
                            .SetProperty(quickNote => quickNote.UpdatedUtc, updatedUtc),
                        token) == 1,
            cancellationToken);

    public Task SetPinnedAsync(Guid id, bool isPinned, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.QuickNotes
                .Where(quickNote => quickNote.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(quickNote => quickNote.IsPinned, isPinned), token),
            cancellationToken);

    public Task SetOrderAsync(Guid noteId, IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default) =>
        SetSortOrdersAsync(
            noteId,
            orderedIds.Select((id, index) => new KeyValuePair<Guid, int>(id, index + 1)).ToList(),
            cancellationToken);

    public Task SetSortOrdersAsync(
        Guid noteId,
        IReadOnlyCollection<KeyValuePair<Guid, int>> sortOrders,
        CancellationToken cancellationToken = default)
    {
        if (sortOrders.Count == 0)
        {
            return Task.CompletedTask;
        }

        return connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                // The note_id condition makes an id of another note (or of a deleted card) a no-op, so a stale list from
                // the panel can never reorder cards it does not show.
                foreach (var (id, sortOrder) in sortOrders)
                {
                    await context.QuickNotes
                        .Where(quickNote => quickNote.Id == id && quickNote.NoteId == noteId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(quickNote => quickNote.SortOrder, sortOrder), token);
                }

                await transaction.CommitAsync(token);
            },
            cancellationToken);
    }

    public Task DeleteAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0)
        {
            return Task.CompletedTask;
        }

        // One statement per id, all in one transaction: the batch is small (a selection in a panel), and a failure
        // part-way must not leave half a selection deleted.
        return connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                foreach (var id in ids)
                {
                    await context.QuickNotes.Where(quickNote => quickNote.Id == id).ExecuteDeleteAsync(token);
                }

                await transaction.CommitAsync(token);
            },
            cancellationToken);
    }

    public Task<bool> DeleteIfUnchangedAsync(Guid id, string expectedText, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
                await context.QuickNotes
                    .Where(quickNote => quickNote.Id == id && quickNote.Text == expectedText)
                    .ExecuteDeleteAsync(token) == 1,
            cancellationToken);

    public Task<IReadOnlyList<Guid>> DeleteManyIfUnchangedAsync(
        IReadOnlyCollection<QuickNote> expected,
        CancellationToken cancellationToken = default)
    {
        if (expected.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<Guid>>([]);
        }

        return connectionFactory.ExecuteAsync<IReadOnlyList<Guid>>(
            async (context, token) =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                List<Guid> deleted = [];
                foreach (var quickNote in expected)
                {
                    var removed = await context.QuickNotes
                        .Where(stored => stored.Id == quickNote.Id && stored.Text == quickNote.Text)
                        .ExecuteDeleteAsync(token);
                    if (removed == 1)
                    {
                        deleted.Add(quickNote.Id);
                    }
                }

                await transaction.CommitAsync(token);
                return deleted;
            },
            cancellationToken);
    }

    public Task DeleteForNoteAsync(Guid noteId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.QuickNotes.Where(quickNote => quickNote.NoteId == noteId).ExecuteDeleteAsync(token),
            cancellationToken);

    /// <summary>
    /// Adds every quick note whose id is not stored yet, in one write transaction, so the check and the insert cannot be
    /// split by another writer and a failure on any row leaves none of them behind.
    /// </summary>
    /// <remarks>
    /// Skipping a stored id makes inserting idempotent: a jot restored by an undo whose row was not yet deleted (a rapid
    /// undo/redo race) is a no-op rather than a primary-key crash. New jots use fresh ids, so this never hides a real
    /// duplicate. An id given twice is added once.
    /// </remarks>
    private static async Task InsertMissingAsync(
        NotPadDbContext context,
        IReadOnlyCollection<QuickNote> quickNotes,
        CancellationToken token)
    {
        await using var transaction = await context.Database.BeginTransactionAsync(token);

        HashSet<Guid> seen = [];
        foreach (var quickNote in quickNotes)
        {
            var id = quickNote.Id;
            if (seen.Add(id) && !await context.QuickNotes.AnyAsync(stored => stored.Id == id, token))
            {
                context.QuickNotes.Add(ToEntity(quickNote));
            }
        }

        await context.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
    }

    /// <summary>A timestamp in the text the column stores, or empty for none, so the stamp compares like the stored values.</summary>
    private static string ToStoredText(DateTime? value) =>
        value is { } utc ? NotPadDbContext.UtcToText.ConvertToProviderTyped(utc) : string.Empty;

    private static QuickNoteEntity ToEntity(QuickNote quickNote) => new()
    {
        Id = quickNote.Id,
        NoteId = quickNote.NoteId,
        Text = quickNote.Text,
        CreatedUtc = quickNote.CreatedUtc,
        IsPinned = quickNote.IsPinned,
        SortOrder = quickNote.SortOrder,
        UpdatedUtc = quickNote.UpdatedUtc
    };

    private static QuickNote ToModel(QuickNoteEntity entity) => new()
    {
        Id = entity.Id,
        NoteId = entity.NoteId,
        Text = entity.Text,
        CreatedUtc = entity.CreatedUtc,
        IsPinned = entity.IsPinned,
        SortOrder = entity.SortOrder,
        UpdatedUtc = entity.UpdatedUtc
    };
}
