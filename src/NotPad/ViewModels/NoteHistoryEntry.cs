namespace NotPad.ViewModels;

/// <summary>One stop in Back/Forward history: a note and, when an editor was showing it, the place in it.</summary>
internal sealed record NoteHistoryEntry(Guid NoteId, EditorPlace? Place);
