namespace NotPad.Core.Notes;

/// <summary>What happened to one line between two versions of a text.</summary>
internal enum DiffKind
{
    Same = 0,

    /// <summary>Only in the newer text.</summary>
    Added = 1,

    /// <summary>Only in the older text.</summary>
    Removed = 2
}
