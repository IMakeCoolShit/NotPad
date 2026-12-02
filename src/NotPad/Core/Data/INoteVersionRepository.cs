using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>Reads and prunes the kept versions of notes.</summary>
/// <remarks>
/// Versions are written only by <see cref="INoteRepository"/> inside the body write they precede, so a version
/// can never exist for a write that did not happen. This repository never inserts.
/// </remarks>
internal interface INoteVersionRepository
{
    /// <summary>A note's versions, newest first, without their text.</summary>
    public Task<IReadOnlyList<NoteVersionSummary>> ListAsync(Guid noteId, int limit, CancellationToken cancellationToken = default);

    public Task<NoteVersion?> GetAsync(Guid versionId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes up to <paramref name="maxRows"/> versions created before <paramref name="olderThanUtc"/> that have at
    /// least <paramref name="keepNewestPerNote"/> newer versions of the same note. Returns the rows deleted.
    /// </summary>
    public Task<int> PruneAsync(DateTime olderThanUtc, int keepNewestPerNote, int maxRows, CancellationToken cancellationToken = default);
}
