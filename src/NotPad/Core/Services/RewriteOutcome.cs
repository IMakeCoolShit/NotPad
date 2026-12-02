namespace NotPad.Core.Services;

/// <summary>How a conditional whole-body rewrite ended.</summary>
internal enum RewriteOutcome
{
    Applied = 1,

    /// <summary>The note changed since the caller read it; nothing was written and no conflict file was made.</summary>
    Stale = 2,

    NoteMissing = 3,

    /// <summary>The rewrite would not have changed anything, so nothing was written.</summary>
    NothingToChange = 4,

    /// <summary>
    /// The note is bound to a disk file; nothing was written. The store never rewrites such a body behind the file's
    /// back: an open tab edits it as typing, and a closed one must be opened first.
    /// </summary>
    LinkedFile = 5,

    /// <summary>
    /// The current body is over <see cref="AppConstants.MAX_NOTE_VERSION_CHARS"/>, so no version of it could be kept;
    /// nothing was written rather than replace text that could not be recovered.
    /// </summary>
    TooLargeToKeep = 6
}
