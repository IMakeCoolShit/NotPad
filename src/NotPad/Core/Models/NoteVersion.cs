namespace NotPad.Core.Models;

/// <summary>One kept version of a note, with its text: what the note said just before it was overwritten.</summary>
/// <param name="LineFunctions">The note's line functions at that moment, as stored (null for none, and for versions kept before V11).</param>
internal sealed record NoteVersion(
    Guid Id, Guid NoteId, string Title, string Content, NoteVersionReason Reason, DateTime CreatedUtc, string? LineFunctions = null);
