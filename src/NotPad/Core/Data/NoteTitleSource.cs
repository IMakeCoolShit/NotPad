namespace NotPad.Core.Data;

/// <summary>What a blank rename needs to choose a title: the start of the body and the bound file, if any.</summary>
/// <param name="ContentStart">The first characters of the body; a title never reads further.</param>
/// <param name="LinkedFilePath">The disk file the note is bound to, or null for a database-only note.</param>
internal readonly record struct NoteTitleSource(string ContentStart, string? LinkedFilePath);
