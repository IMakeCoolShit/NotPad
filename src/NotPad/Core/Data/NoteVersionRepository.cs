using Microsoft.EntityFrameworkCore;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>LINQ over <c>note_versions</c>.</summary>
internal sealed class NoteVersionRepository(NotPadDbContextFactory connectionFactory) : INoteVersionRepository
{
    /// <remarks>Versions stamped with the same instant are ordered by id, descending: insertion order (the rowid) is not mapped.</remarks>
    public Task<IReadOnlyList<NoteVersionSummary>> ListAsync(Guid noteId, int limit, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlyList<NoteVersionSummary>>(
            async (context, token) =>
            {
                var take = Math.Clamp(limit, 1, AppConstants.MAX_NOTE_VERSIONS_PER_NOTE);

                return await context.NoteVersions
                    .Where(version => version.NoteId == noteId)
                    .OrderByDescending(version => version.CreatedUtc)
                    .ThenByDescending(version => version.Id)
                    .Take(take)
                    .Select(version => new NoteVersionSummary(
                        version.Id, version.NoteId, version.Title, version.CharCount, (NoteVersionReason)version.Reason, version.CreatedUtc))
                    .ToListAsync(token);
            },
            cancellationToken);

    public Task<NoteVersion?> GetAsync(Guid versionId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.NoteVersions
                .Where(version => version.Id == versionId)
                .Select(version => new NoteVersion(
                    version.Id,
                    version.NoteId,
                    version.Title,
                    version.Content,
                    (NoteVersionReason)version.Reason,
                    version.CreatedUtc,
                    version.LineFunctions))
                .FirstOrDefaultAsync(token),
            cancellationToken);

    /// <remarks>
    /// The retention pass: one <c>DELETE</c> over a capped subquery. The correlated count walks <c>ix_note_versions_note</c>,
    /// and <paramref name="maxRows"/> keeps one statement from holding the write lock over an arbitrarily large history.
    /// </remarks>
    public Task<int> PruneAsync(DateTime olderThanUtc, int keepNewestPerNote, int maxRows, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) =>
            {
                var keep = Math.Max(0, keepNewestPerNote);
                var batch = Math.Max(1, maxRows);

                return context.NoteVersions
                    .Where(version => version.CreatedUtc < olderThanUtc
                        && context.NoteVersions.Count(newer => newer.NoteId == version.NoteId && newer.CreatedUtc > version.CreatedUtc) >= keep)
                    .Take(batch)
                    .ExecuteDeleteAsync(token);
            },
            cancellationToken);
}
