namespace NotPad.Core.Notes;

/// <summary>A line that is a Markdown task item.</summary>
/// <param name="IsDone">True for <c>[x]</c> or <c>[X]</c>.</param>
/// <param name="Text">Everything after <c>[ ] </c>, untrimmed.</param>
/// <param name="MarkColumn">Zero-based column of the mark character between the brackets.</param>
internal readonly record struct TodoLine(bool IsDone, string Text, int MarkColumn);
