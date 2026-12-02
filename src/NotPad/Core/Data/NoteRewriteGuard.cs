namespace NotPad.Core.Data;

/// <summary>What a store-side rewrite must know before it may replace a note's body, read without the body itself.</summary>
/// <param name="ContentLength">The current body's length in characters.</param>
/// <param name="IsLinkedToFile">True when the note is bound to a disk file, whose text the store must not rewrite.</param>
internal readonly record struct NoteRewriteGuard(long ContentLength, bool IsLinkedToFile);
