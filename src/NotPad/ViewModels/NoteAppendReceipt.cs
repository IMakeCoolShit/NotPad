namespace NotPad.ViewModels;

/// <summary>What became of an append, and exactly the text it added to the end of the note.</summary>
/// <param name="Outcome">Where the text went, or why it did not.</param>
/// <param name="Appended">
/// The text now ending the note because of this append, line break before it included; empty when nothing was
/// written. Handing it to <see cref="INoteWriter.RemoveAppendedAsync"/> takes the append back out.
/// </param>
internal sealed record NoteAppendReceipt(NoteWriteOutcome Outcome, string Appended);

/// <summary>What became of taking a just-sent quick note back out of its note.</summary>
/// <remarks>Lives beside <see cref="NoteAppendReceipt"/> because it only answers <see cref="INoteWriter.RemoveAppendedAsync"/>.</remarks>
internal enum JotUndoOutcome
{
    /// <summary>The appended text was removed, keeping the previous body as an undo step or a version.</summary>
    Removed = 1,

    /// <summary>The end of the note no longer matches what was appended; nothing was changed.</summary>
    Changed = 2,

    /// <summary>The note no longer exists.</summary>
    NoteMissing = 3,

    /// <summary>The note cannot be written here: a huge, file-backed or still-loading tab, a note bound to a file, or one too large to keep a version of.</summary>
    NotWritable = 4
}
