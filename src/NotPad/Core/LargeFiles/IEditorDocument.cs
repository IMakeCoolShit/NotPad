namespace NotPad.Core.LargeFiles;

/// <summary>
/// The text model the editor control draws and edits, addressed by (line, column). A file-backed
/// document (<see cref="HugeTextDocument"/>) reads lines from disk; an in-memory one
/// (<see cref="InMemoryDocument"/>) holds a note's text. The one editor works over either.
/// </summary>
internal interface IEditorDocument
{
    /// <summary>Number of lines in the document.</summary>
    public long LineCount { get; }

    /// <summary>True once anything has been edited.</summary>
    public bool IsModified { get; }

    public bool CanUndo { get; }

    public bool CanRedo { get; }

    /// <summary>The text of one line (no trailing newline).</summary>
    public string GetLine(long index);

    /// <summary>The number of characters on a line.</summary>
    public int GetLineLength(long index);

    /// <summary>The text between two caret positions, or null if it would exceed <paramref name="maxChars"/>.</summary>
    public string? GetTextRange(long startLine, int startColumn, long endLine, int endColumn, int maxChars);

    /// <summary>Inserts text at a caret (splitting on newlines) and returns the caret after it. One undo step.</summary>
    public (long Line, int Column) InsertText(long line, int column, string text);

    /// <summary>Deletes the text between two caret positions and returns the caret at the start. One step.</summary>
    public (long Line, int Column) DeleteRange(long startLine, int startColumn, long endLine, int endColumn);

    /// <summary>Adds an indent to the start of every line in a range, as one undoable step.</summary>
    public void IndentLines(long startLine, long endLine, string indent);

    /// <summary>Removes up to <paramref name="spaces"/> leading spaces (or one tab) from a range of lines.</summary>
    public void OutdentLines(long startLine, long endLine, int spaces);

    /// <summary>Replaces a run of whole lines with new ones, as one undoable step.</summary>
    public void ReplaceLines(long startLine, long count, IReadOnlyList<string> newLines);

    public void Undo();

    public void Redo();
}
