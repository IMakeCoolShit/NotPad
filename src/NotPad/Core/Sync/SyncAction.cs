namespace NotPad.Core.Sync;

/// <summary>What one pass does for one note, decided by <see cref="SyncDecision.Decide"/>.</summary>
internal enum SyncAction
{
    UpToDate = 1,

    /// <summary>Only the note changed: overwrite the file with the note.</summary>
    WriteOurs = 2,

    /// <summary>Only the file changed: import it into the note, keeping a version first.</summary>
    ImportTheirs = 3,

    /// <summary>Both changed differently: keep two copies of the file, then write the note.</summary>
    Conflict = 4,

    /// <summary>The mirrored file was deleted outside the app: the note wins and the file comes back.</summary>
    RecreateFile = 5,

    CreateFile = 6,

    /// <summary>The file already says what the note says: just remember it.</summary>
    AdoptExisting = 7,

    /// <summary>An unknown file holds the name and differs: never touch it, use another name.</summary>
    CreateUnderNewName = 8
}