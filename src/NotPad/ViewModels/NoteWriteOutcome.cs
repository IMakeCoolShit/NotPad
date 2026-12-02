namespace NotPad.ViewModels;

/// <summary>What became of text appended through <see cref="INoteWriter"/>.</summary>
internal enum NoteWriteOutcome
{
    /// <summary>Went into the open tab's buffer and was saved with it.</summary>
    AppendedToTab = 1,

    /// <summary>The note was not open; the store appended it.</summary>
    AppendedToStore = 2,

    /// <summary>The note no longer exists.</summary>
    NoteMissing = 3,

    /// <summary>The note cannot take appended text: a huge, file-backed or still-loading tab, or a note bound to a file.</summary>
    NotAppendable = 4
}
