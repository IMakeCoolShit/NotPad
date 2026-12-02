namespace NotPad.Core.LargeFiles;

/// <summary>A match within one line: the character column where it starts and its length (always at least 1).</summary>
internal readonly record struct SearchHitInLine(int Column, int Length);
