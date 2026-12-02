namespace NotPad.Core.Models;

/// <summary>A flat, named group of notes. A note is unfiled or in exactly one folder.</summary>
/// <param name="NoteCount">Notes filed in the folder when it was read.</param>
internal sealed record NoteFolder(Guid Id, string Name, DateTime CreatedUtc, int NoteCount);