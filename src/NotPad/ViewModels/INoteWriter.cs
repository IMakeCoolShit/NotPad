namespace NotPad.ViewModels;

/// <summary>Writes into a note from outside its editor without racing an open tab.</summary>
/// <remarks>
/// An open note's buffer is the truth: writing to the store underneath it would make the tab's next
/// autosave a conflict. So an open note is written through its tab, and only a closed one through the store.
/// </remarks>
internal interface INoteWriter
{
    /// <summary>
    /// Appends <paramref name="text"/> as new last line(s): through the tab when the note is open, else through the store.
    /// The receipt carries exactly what was added, for <see cref="RemoveAppendedAsync"/>.
    /// </summary>
    public Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default);

    /// <summary>
    /// Takes <paramref name="appended"/> (a receipt's <see cref="NoteAppendReceipt.Appended"/>) back off the end of the
    /// note, only while the note still ends with exactly it: through the tab when open, else through the store.
    /// </summary>
    public Task<JotUndoOutcome> RemoveAppendedAsync(Guid noteId, string appended, CancellationToken cancellationToken = default);

    /// <summary>The note's open tab, or null.</summary>
    public NoteTabViewModel? FindOpenTab(Guid noteId);
}
