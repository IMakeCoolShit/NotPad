namespace NotPad.Core.Data;

/// <summary>What a title write found.</summary>
internal enum TitleWriteOutcome
{
    /// <summary>No row has that id; nothing was written.</summary>
    NoteMissing = 0,

    /// <summary>Written, and the row still carried the expected timestamp (or none was stated).</summary>
    Written = 1,

    /// <summary>Written over a row another writer had changed since the caller last saw it.</summary>
    WrittenOverNewerRow = 2
}
