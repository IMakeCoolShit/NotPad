namespace NotPad.Core.Services;

/// <summary>What happened to an append.</summary>
/// <param name="Applied">True when the text was appended.</param>
/// <param name="UpdatedUtc">The timestamp the row now carries; default when nothing was written.</param>
/// <param name="NoteWasDeleted">True when the note is gone and nothing was written.</param>
/// <param name="Appended">
/// Exactly what now ends the body because of this append, line break before it included; empty when nothing was
/// written. Handing it back to <see cref="INoteService.RemoveTrailingTextAsync"/> takes the append back out.
/// </param>
internal sealed record AppendResult(bool Applied, DateTime UpdatedUtc, bool NoteWasDeleted, string Appended);
