namespace NotPad.Models;

/// <summary>Where sending from the quick-note box puts the jot.</summary>
internal enum QuickCaptureTarget
{
    /// <summary>Appended to the "Inbox" note, created on demand.</summary>
    Inbox = 0,

    /// <summary>Kept as a quick note beside the current tab, as before.</summary>
    CurrentNote = 1,

    /// <summary>Appended to one chosen note, named by <see cref="NotesPreferences.TargetNoteId"/>.</summary>
    Note = 2
}
