namespace NotPad.Core.Models;

/// <summary>A sync row with its note's current title and folder, so a pass can see a file that should move.</summary>
internal sealed record SyncRowWithNote(SyncFileState State, string Title, Guid? FolderId);