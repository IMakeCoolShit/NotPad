using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>Folder sync's memory: per note and sync folder, the mirrored file and the hash both sides last agreed on.</summary>
/// <remarks>
/// <para>
/// Rows have no foreign key to <c>notes</c> on purpose: when a note is deleted its row must survive so the next
/// pass can remove the mirrored file (only if the file is unchanged since the last sync).
/// </para>
/// <para>
/// Rows of other folders are kept when the user switches folders, so switching back finds the files sync wrote
/// there as sync's own rather than adopting them as the user's.
/// </para>
/// </remarks>
internal interface ISyncStateRepository
{
    public Task<SyncFileState?> GetAsync(Guid noteId, string folderKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Rows of <paramref name="folderKey"/> whose note still exists, after <paramref name="afterNoteId"/> (all when
    /// null), in note-id order with the note's title and folder: a resumable cursor.
    /// </summary>
    public Task<IReadOnlyList<SyncRowWithNote>> ListAfterWithNotesAsync(
        string folderKey, Guid? afterNoteId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Unlinked notes with no row in <paramref name="folderKey"/>, or changed since their row was written; newest first.</summary>
    public Task<IReadOnlyList<SyncCandidate>> ListChangedNotesAsync(string folderKey, int limit, CancellationToken cancellationToken = default);

    /// <summary>Rows of <paramref name="folderKey"/> whose note no longer exists.</summary>
    public Task<IReadOnlyList<SyncFileState>> ListOrphansAsync(string folderKey, int limit, CancellationToken cancellationToken = default);

    public Task UpsertAsync(SyncFileState state, CancellationToken cancellationToken = default);

    public Task DeleteAsync(Guid noteId, string folderKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when another note already owns <paramref name="relativePath"/> in <paramref name="folderKey"/>, compared
    /// ignoring case with full Unicode case mapping.
    /// </summary>
    public Task<bool> IsPathTakenAsync(string folderKey, string relativePath, Guid exceptNoteId, CancellationToken cancellationToken = default);
}
