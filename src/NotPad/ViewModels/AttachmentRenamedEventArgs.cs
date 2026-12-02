namespace NotPad.ViewModels;

/// <summary>Raised after an attachment's display name changes, so links in the note can follow.</summary>
internal sealed class AttachmentRenamedEventArgs(Guid noteId, string oldName, string newName) : EventArgs
{
    public Guid NoteId => noteId;

    public string OldName => oldName;

    public string NewName => newName;
}
