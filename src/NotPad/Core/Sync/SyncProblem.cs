namespace NotPad.Core.Sync;

/// <summary>Why folder sync cannot run against the configured folder, or <see cref="None"/>.</summary>
internal enum SyncProblem
{
    None = 0,

    /// <summary>Sync is switched off, or no folder is configured.</summary>
    Disabled = 1,

    /// <summary>The folder does not exist. A pass never recreates it: it may be an unplugged drive.</summary>
    FolderMissing = 2,

    FolderNotWritable = 3,

    /// <summary>The folder is the data folder, inside it, or contains it.</summary>
    FolderInsideDataRoot = 4
}