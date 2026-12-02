namespace NotPad.Core.Data;

/// <summary>What an append wrote: the row's new timestamp, the title it now holds, and whether a line break went before the text.</summary>
internal readonly record struct AppendOutcome(DateTime UpdatedUtc, string Title, bool AddedSeparator);
