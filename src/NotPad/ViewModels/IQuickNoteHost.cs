namespace NotPad.ViewModels;

/// <summary>What the quick notes panel asks of the shell: writing into other notes, opening one, the clipboard and the status bar.</summary>
/// <remarks>
/// The panel never reaches into the shell view model directly, so its tests build a <see cref="QuickNoteShellHost"/>
/// from lambdas instead of a whole shell.
/// </remarks>
internal interface IQuickNoteHost
{
    /// <summary>Appends <paramref name="text"/> to the end of a note, through its tab when open (see <see cref="INoteWriter"/>).</summary>
    public Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default);

    /// <summary>Creates a note holding <paramref name="text"/>, its title following the first line, without opening it. Returns its id.</summary>
    public Task<Guid> CreateNoteAsync(string text, CancellationToken cancellationToken = default);

    /// <summary>Opens the note in a tab, or selects its tab.</summary>
    public Task OpenNoteAsync(Guid noteId);

    public Task CopyTextAsync(string text);

    /// <summary>A short message in the shell's status bar.</summary>
    public void ShowStatus(string message);

    /// <summary>A fresh note picker, for "Send to note".</summary>
    public NotePickerViewModel CreatePicker();
}
