namespace NotPad.Core.Models;

/// <summary>One kept version of a note, without its text, for the history list.</summary>
/// <param name="CharCount">Length of the kept text in characters.</param>
internal sealed record NoteVersionSummary(Guid Id, Guid NoteId, string Title, int CharCount, NoteVersionReason Reason, DateTime CreatedUtc);
