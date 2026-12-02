namespace NotPad.Core.Data;

/// <summary>What a folder create or rename found.</summary>
internal enum FolderWriteOutcome
{
    Applied = 1,

    /// <summary>Another folder already has that name, ignoring case; nothing was written.</summary>
    NameTaken = 2,

    /// <summary>No folder has that id; nothing was written.</summary>
    Missing = 3,

    /// <summary>There are already <see cref="AppConstants.MAX_FOLDERS"/> folders; nothing was written.</summary>
    LimitReached = 4,

    /// <summary>The name was rejected before reaching the database.</summary>
    Invalid = 5
}