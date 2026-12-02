namespace NotPad.Core.Sync;

/// <summary>What one sync pass did. Counts only: never a title or a word of content.</summary>
/// <param name="Written">Files created or overwritten from notes.</param>
/// <param name="Imported">Notes updated from their files.</param>
/// <param name="Renamed">Unchanged files moved to follow a note's new title or folder.</param>
/// <param name="Deleted">Unchanged files removed because their note was deleted.</param>
/// <param name="Skipped">Notes left for a later pass: being edited, raced, too large or not UTF-8.</param>
/// <param name="HasMore">A page was full, so another pass has been requested.</param>
/// <param name="Errors">Notes or files a pass failed on (a file that could not be written or read); retried next pass.</param>
/// <param name="LastConflictPath">The copy of the file kept in the sync folder by the last conflict, if any.</param>
/// <param name="Unsyncable">
/// The part of <paramref name="Skipped"/> that will not clear by itself: files too large or not UTF-8. The rest of
/// Skipped (a note being edited, a race) is routine and retried.
/// </param>
internal sealed record FolderSyncReport(
    DateTime FinishedUtc,
    int Written,
    int Imported,
    int Conflicts,
    int Renamed,
    int Deleted,
    int Skipped,
    int Errors,
    bool HasMore,
    SyncProblem Problem,
    string? LastConflictPath,
    int Unsyncable = 0)
{
    /// <summary>True when the user should hear about this pass: files failed, or files sync will never handle as they are.</summary>
    public bool NeedsAttention => Errors > 0 || Unsyncable > 0;

    public static FolderSyncReport Disabled(DateTime finishedUtc) =>
        new(finishedUtc, 0, 0, 0, 0, 0, 0, 0, HasMore: false, SyncProblem.Disabled, LastConflictPath: null);
}