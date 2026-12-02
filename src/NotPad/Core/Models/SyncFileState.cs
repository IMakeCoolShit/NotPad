namespace NotPad.Core.Models;

/// <summary>What folder sync last agreed a note and its mirrored file both said.</summary>
/// <remarks>
/// <see cref="SyncedHash"/> is the merge base: a side whose hash differs from it has changed since the last sync.
/// Length and modification time let a pass skip hashing a file that has not been touched.
/// </remarks>
/// <param name="FolderKey">Identifies the sync folder; a note has one row per folder it was synced to.</param>
/// <param name="RelativePath">The file's path under the sync folder; stable once assigned.</param>
/// <param name="Adopted">
/// The file was already there, byte-identical, when sync first mapped it: the user's own file, not one sync made.
/// Sync never deletes an adopted file when its note is deleted; it only forgets the mapping.
/// </param>
internal sealed record SyncFileState(
    Guid NoteId,
    string FolderKey,
    string RelativePath,
    long SyncedHash,
    DateTime SyncedUpdatedUtc,
    long FileLength,
    DateTime FileMtimeUtc,
    bool Adopted = false);
