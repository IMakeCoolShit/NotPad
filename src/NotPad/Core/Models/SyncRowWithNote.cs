namespace NotPad.Core.Models;

/// <summary>A sync row with its note's current folder, so a pass can see a file that should move.</summary>
/// <remarks>Not the title: a rename is a note-side change, so the note comes through the changed-notes list instead.</remarks>
internal sealed record SyncRowWithNote(SyncFileState State, Guid? FolderId);