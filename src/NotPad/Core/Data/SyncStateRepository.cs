using Microsoft.EntityFrameworkCore;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>LINQ over <c>sync_files</c>: one row per note per sync folder.</summary>
/// <remarks>
/// <c>path_key</c> is the relative path upper-cased in C# (<see cref="PathKey"/>): SQLite's NOCASE folds ASCII only,
/// while Windows and macOS fold every letter, so "Über.md" and "über.md" must collide here as they do on disk.
/// </remarks>
internal sealed class SyncStateRepository(NotPadDbContextFactory connectionFactory) : ISyncStateRepository
{
    public Task<SyncFileState?> GetAsync(Guid noteId, string folderKey, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.SyncFiles
                .Where(row => row.NoteId == noteId && row.FolderKey == folderKey)
                .Select(row => ToState(row))
                .FirstOrDefaultAsync(token),
            cancellationToken);

    /// <remarks>
    /// The mapped-file page: an inner join, so rows whose note is gone drop out. Of the note only the title and folder are
    /// read, both covered (with the id) by <c>ix_notes_sync_page</c>; <c>folder_id</c> is stored after <c>content</c>, so
    /// whenever SQLite reads it from the note row instead, it walks the body's overflow pages.
    /// </remarks>
    public Task<IReadOnlyList<SyncRowWithNote>> ListAfterWithNotesAsync(
        string folderKey, Guid? afterNoteId, int limit, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlyList<SyncRowWithNote>>(
            async (context, token) =>
            {
                var take = ClampLimit(limit);
                var rows = context.SyncFiles.Where(row => row.FolderKey == folderKey);
                if (afterNoteId is { } after)
                {
                    rows = rows.Where(row => row.NoteId > after);
                }

                return await rows
                    .Join(context.Notes, row => row.NoteId, note => note.Id, (row, note) => new { Row = row, note.Title, note.FolderId })
                    .OrderBy(joined => joined.Row.NoteId)
                    .Take(take)
                    .Select(joined => new SyncRowWithNote(ToState(joined.Row), joined.Title, joined.FolderId))
                    .ToListAsync(token);
            },
            cancellationToken);

    /// <summary>File-linked notes are excluded: they already live in a file of their own.</summary>
    /// <remarks>
    /// The exclusion is a <c>NOT IN</c> over the linked notes' ids, evaluated once, rather than a test of
    /// <c>linked_file_path</c> in the outer scan: that column is stored after <c>content</c>, while the outer scan otherwise
    /// reads only the id (stored first) and <c>updated_utc</c> (from <c>ix_notes_updated</c>). Notes updated at the same
    /// instant are ordered by id: insertion order (the rowid) is not mapped.
    /// </remarks>
    public Task<IReadOnlyList<SyncCandidate>> ListChangedNotesAsync(string folderKey, int limit, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlyList<SyncCandidate>>(
            async (context, token) =>
            {
                var take = ClampLimit(limit);
                var linked = context.Notes.Where(note => note.LinkedFilePath != null).Select(note => note.Id);
                var states = context.SyncFiles.Where(row => row.FolderKey == folderKey);

                var changed =
                    from note in context.Notes
                    join row in states on note.Id equals row.NoteId into noteRows
                    from row in noteRows.DefaultIfEmpty()
                    where !linked.Contains(note.Id) && (row == null || row.SyncedUpdatedUtc != note.UpdatedUtc)
                    orderby note.UpdatedUtc descending, note.Id
                    select new SyncCandidate(note.Id, note.UpdatedUtc, row != null);

                return await changed.Take(take).ToListAsync(token);
            },
            cancellationToken);

    public Task<IReadOnlyList<SyncFileState>> ListOrphansAsync(string folderKey, int limit, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlyList<SyncFileState>>(
            async (context, token) =>
            {
                var take = ClampLimit(limit);

                return await context.SyncFiles
                    .Where(row => row.FolderKey == folderKey && !context.Notes.Any(note => note.Id == row.NoteId))
                    .OrderBy(row => row.NoteId)
                    .Take(take)
                    .Select(row => ToState(row))
                    .ToListAsync(token);
            },
            cancellationToken);

    /// <summary>Inserts or updates a note's row in one folder. Adoption, once recorded, sticks.</summary>
    /// <remarks>
    /// Updates the row and inserts it only when the update found none, in one transaction: the update takes the write lock,
    /// so no other writer can insert the row between the two statements. A path another note owns in the folder breaks
    /// <c>ux_sync_files_path</c> and surfaces as <see cref="DataStoreFailure.Duplicate"/>.
    /// </remarks>
    public Task UpsertAsync(SyncFileState state, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                var pathKey = PathKey(state.RelativePath);
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                var updated = await context.SyncFiles
                    .Where(row => row.NoteId == state.NoteId && row.FolderKey == state.FolderKey)
                    .ExecuteUpdateAsync(
                        setters =>
                        {
                            setters
                                .SetProperty(row => row.RelativePath, state.RelativePath)
                                .SetProperty(row => row.PathKey, pathKey)
                                .SetProperty(row => row.SyncedHash, state.SyncedHash)
                                .SetProperty(row => row.SyncedUpdatedUtc, state.SyncedUpdatedUtc)
                                .SetProperty(row => row.FileLength, state.FileLength)
                                .SetProperty(row => row.FileMtimeUtc, state.FileMtimeUtc);

                            // The flag is only ever raised, never cleared: the stored value becomes the larger of the two.
                            if (state.Adopted)
                            {
                                setters.SetProperty(row => row.Adopted, true);
                            }
                        },
                        token);

                if (updated == 0)
                {
                    context.SyncFiles.Add(new SyncFileEntity
                    {
                        NoteId = state.NoteId,
                        FolderKey = state.FolderKey,
                        RelativePath = state.RelativePath,
                        PathKey = pathKey,
                        SyncedHash = state.SyncedHash,
                        SyncedUpdatedUtc = state.SyncedUpdatedUtc,
                        FileLength = state.FileLength,
                        FileMtimeUtc = state.FileMtimeUtc,
                        Adopted = state.Adopted
                    });
                    await context.SaveChangesAsync(token);
                }

                await transaction.CommitAsync(token);
            },
            cancellationToken);

    public Task DeleteAsync(Guid noteId, string folderKey, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.SyncFiles
                .Where(row => row.NoteId == noteId && row.FolderKey == folderKey)
                .ExecuteDeleteAsync(token),
            cancellationToken);

    public Task<bool> IsPathTakenAsync(string folderKey, string relativePath, Guid exceptNoteId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) =>
            {
                var pathKey = PathKey(relativePath);

                return context.SyncFiles.AnyAsync(
                    row => row.FolderKey == folderKey && row.PathKey == pathKey && row.NoteId != exceptNoteId,
                    token);
            },
            cancellationToken);

    public Task<Guid?> FindNoteIdByPathAsync(string folderKey, string relativePath, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) =>
            {
                var pathKey = PathKey(relativePath);

                return context.SyncFiles
                    .Where(row => row.FolderKey == folderKey && row.PathKey == pathKey && context.Notes.Any(note => note.Id == row.NoteId))
                    .Select(row => (Guid?)row.NoteId)
                    .FirstOrDefaultAsync(token);
            },
            cancellationToken);

    /// <summary>The comparison key of a relative path: upper-cased with full Unicode case mapping.</summary>
    internal static string PathKey(string relativePath) => relativePath.ToUpperInvariant();

    private static int ClampLimit(int limit) => Math.Clamp(limit, 1, AppConstants.MAX_SYNC_NOTES_PER_PASS);

    private static SyncFileState ToState(SyncFileEntity row) => new(
        row.NoteId, row.FolderKey, row.RelativePath, row.SyncedHash, row.SyncedUpdatedUtc, row.FileLength, row.FileMtimeUtc, row.Adopted);
}
