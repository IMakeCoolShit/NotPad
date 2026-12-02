namespace NotPad.Core.Spelling;

/// <summary>A word found on a line: its start column and length in chars.</summary>
internal readonly record struct WordSpan(int Start, int Length);
