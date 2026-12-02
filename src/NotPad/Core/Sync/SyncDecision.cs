namespace NotPad.Core.Sync;

/// <summary>The three-way decision at the heart of folder sync. Pure, so every row of the table is tested.</summary>
/// <remarks>
/// <para>
/// <b>The base is the hash both sides last agreed on.</b> A side whose hash differs from it changed since the last
/// pass. Only when both changed, and changed differently, is there a conflict; nothing here ever drops either side.
/// </para>
/// </remarks>
internal static class SyncDecision
{
    /// <param name="hasState">A <c>sync_files</c> row exists for the note in this folder.</param>
    /// <param name="baseHash">The row's synced hash; ignored without state.</param>
    /// <param name="oursHash">Hash of the note's text.</param>
    /// <param name="fileExists">The mapped file exists.</param>
    /// <param name="theirsHash">Hash of the file's bytes; ignored when it does not exist.</param>
    public static SyncAction Decide(bool hasState, long baseHash, long oursHash, bool fileExists, long theirsHash)
    {
        if (!hasState)
        {
            if (!fileExists)
            {
                return SyncAction.CreateFile;
            }

            return theirsHash == oursHash ? SyncAction.AdoptExisting : SyncAction.CreateUnderNewName;
        }

        if (!fileExists)
        {
            return SyncAction.RecreateFile;
        }

        var theirsChanged = theirsHash != baseHash;
        var oursChanged = oursHash != baseHash;

        if (!theirsChanged)
        {
            return oursChanged ? SyncAction.WriteOurs : SyncAction.UpToDate;
        }

        if (!oursChanged)
        {
            return SyncAction.ImportTheirs;
        }

        return theirsHash == oursHash ? SyncAction.AdoptExisting : SyncAction.Conflict;
    }
}