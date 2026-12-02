namespace NotPad.ViewModels;

/// <summary>Where the user was in a note: the caret and the document line at the top of the view, all zero-based.</summary>
/// <param name="CaretLine">Document line of the caret.</param>
/// <param name="CaretColumn">Column of the caret on that line.</param>
/// <param name="FirstVisibleLine">The document line (not display line) at the top of the view.</param>
internal readonly record struct EditorPlace(long CaretLine, int CaretColumn, long FirstVisibleLine);
