namespace NotPad.Core.LargeFiles;

/// <summary>
/// An editable view of a huge file that keeps only the edited lines in memory. Everything unchanged
/// is still read a line at a time from disk; a save writes the file back in place.
/// </summary>
/// <remarks>
/// <para>
/// The document is a list of <i>pieces</i>, each either a run of original lines (a start line and a
/// count, read straight from the file) or a run of added lines (strings held in memory). A brand-new
/// document is a single original run spanning the whole file, so opening a twenty-gigabyte file costs
/// nothing. Editing a line splits the original run around it and drops in a one-line added run, so the
/// memory the document holds is exactly the text the user has typed — never the file.
/// </para>
/// <para>
/// Saving is done in place in the same file, with no temporary copy: only the spans that move are
/// shifted within the file, and unedited runs are left byte-for-byte where they are, so line endings
/// and encoding are preserved. Before writing, the whole intent is recorded in a small journal
/// (<see cref="SaveJournal"/>) holding only the changed bytes and a durable frontier; a save that a
/// crash interrupts is completed on next open by replaying the journal against the side of the file
/// that was not yet finalised — the part still holding the original bytes.
/// </para>
/// </remarks>
internal sealed partial class HugeTextDocument : IEditorDocument
{
    private readonly LargeFileModel _model;
    private readonly List<Piece> _pieces = [];
    private readonly List<long> _starts = [];   // first virtual line of each piece; rebuilt on edit
    private readonly Stack<SpliceOp> _undo = new();
    private readonly Stack<SpliceOp> _redo = new();
    private readonly byte[] _newline;
    private readonly string _newlineText;

    private long _lineCount;
    private readonly bool _finalNewline;

    public HugeTextDocument(LargeFileModel model)
    {
        _model = model;
        _finalNewline = model.EndsWithNewline;
        _newlineText = DetectNewline(model);
        _newline = model.Encoding.GetBytes(_newlineText);

        if (model.LineCount > 0)
        {
            _pieces.Add(new OriginalPiece(0, model.LineCount));
        }

        Reindex();
    }

    /// <summary>Number of lines in the edited document.</summary>
    public long LineCount => _lineCount;

    /// <summary>True once anything has been edited; a clean document needs no save.</summary>
    public bool IsModified { get; private set; }

    /// <summary>
    /// The most changed lines <see cref="MatchesOriginal"/> will read from disk to compare before it
    /// gives up and assumes the document differs. Keeps the check bounded by edit activity, not file size.
    /// </summary>
    private const int MATCH_ORIGINAL_LINE_CAP = 8192;

    /// <summary>
    /// True when the document is byte-identical to the file it was opened from — either because there
    /// were never any edits, or because the edits (by undo OR by hand) reproduce the original text.
    /// This is how a manual revert clears the modified state; the check reads only the changed lines
    /// from disk (bounded by <see cref="MATCH_ORIGINAL_LINE_CAP"/>), never the whole file.
    /// </summary>
    public bool IsUnchangedFromOriginal => !IsModified || MatchesOriginal();

    /// <summary>
    /// Compares the current content against the original file, reading only the lines that could have
    /// changed (Added pieces and out-of-place Original pieces). Returns false as soon as a difference is
    /// found, the line count differs, or the comparison would exceed the cap.
    /// </summary>
    private bool MatchesOriginal()
    {
        if (_lineCount != _model.LineCount)
        {
            return false;
        }

        long virtualPos = 0;
        var compared = 0;
        foreach (var piece in _pieces)
        {
            switch (piece)
            {
                case OriginalPiece original when original.Start == virtualPos:
                    // Original text sitting where it started: identical to the file, no read needed.
                    virtualPos += original.Count;
                    break;

                case OriginalPiece original:
                    // Original text moved to a new position: compare each line to the file at this spot.
                    for (long k = 0; k < original.Count; k++)
                    {
                        if (++compared > MATCH_ORIGINAL_LINE_CAP)
                        {
                            return false;
                        }

                        if (!string.Equals(_model.GetLine(original.Start + k), _model.GetLine(virtualPos + k), StringComparison.Ordinal))
                        {
                            return false;
                        }
                    }

                    virtualPos += original.Count;
                    break;

                case AddedPiece added:
                    foreach (var line in added.Lines)
                    {
                        if (++compared > MATCH_ORIGINAL_LINE_CAP)
                        {
                            return false;
                        }

                        if (!string.Equals(line, _model.GetLine(virtualPos), StringComparison.Ordinal))
                        {
                            return false;
                        }

                        virtualPos++;
                    }

                    break;
            }
        }

        return true;
    }

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    /// <summary>The text of one line, read from memory if edited or from disk if not.</summary>
    public string GetLine(long index)
    {
        if (index < 0 || index >= _lineCount)
        {
            return string.Empty;
        }

        var piece = FindPiece(index);
        var local = index - _starts[piece];
        return _pieces[piece] switch
        {
            OriginalPiece original => _model.GetLine(original.Start + local),
            AddedPiece added => added.Lines[(int)local],
            _ => string.Empty,
        };
    }

    /// <summary>Replaces the text of one line.</summary>
    public void ReplaceLine(long index, string text) => Apply(index, 1, [text]);

    /// <summary>Replaces a run of whole lines with new ones, as one undoable step.</summary>
    public void ReplaceLines(long startLine, long count, IReadOnlyList<string> newLines) => Apply(startLine, count, newLines);

    /// <summary>Inserts a new line before <paramref name="index"/> (or appends when index == LineCount).</summary>
    public void InsertLine(long index, string text) => Apply(index, 0, [text]);

    /// <summary>Deletes a run of whole lines.</summary>
    public void DeleteLines(long index, long count) => Apply(index, count, []);

    /// <summary>Splits one line at a column into two lines.</summary>
    public void SplitLine(long index, int column)
    {
        var text = GetLine(index);
        column = Math.Clamp(column, 0, text.Length);
        Apply(index, 1, [text[..column], text[column..]]);
    }

    /// <summary>Joins a line with the one after it into a single line.</summary>
    public void JoinWithNext(long index)
    {
        if (index < 0 || index + 1 >= _lineCount)
        {
            return;
        }

        Apply(index, 2, [GetLine(index) + GetLine(index + 1)]);
    }

    /// <summary>The number of characters on a line.</summary>
    public int GetLineLength(long index) => GetLine(index).Length;

    /// <summary>Adds an indent to the start of every line in a range, as one undoable step.</summary>
    public void IndentLines(long startLine, long endLine, string indent)
    {
        startLine = Math.Clamp(startLine, 0, Math.Max(0, _lineCount - 1));
        endLine = Math.Clamp(endLine, startLine, Math.Max(0, _lineCount - 1));
        var count = endLine - startLine + 1;
        var lines = new string[count];
        for (long i = 0; i < count; i++)
        {
            lines[i] = indent + GetLine(startLine + i);
        }

        Apply(startLine, count, lines);
    }

    /// <summary>Removes up to <paramref name="spaces"/> leading spaces (or one tab) from a range of lines.</summary>
    public void OutdentLines(long startLine, long endLine, int spaces)
    {
        startLine = Math.Clamp(startLine, 0, Math.Max(0, _lineCount - 1));
        endLine = Math.Clamp(endLine, startLine, Math.Max(0, _lineCount - 1));
        var count = endLine - startLine + 1;
        var lines = new string[count];
        for (long i = 0; i < count; i++)
        {
            var line = GetLine(startLine + i);
            var remove = 0;
            while (remove < spaces && remove < line.Length && line[remove] == ' ')
            {
                remove++;
            }

            if (remove == 0 && line.Length > 0 && line[0] == '\t')
            {
                remove = 1;
            }

            lines[i] = line[remove..];
        }

        Apply(startLine, count, lines);
    }

    /// <summary>
    /// Inserts text at a caret, splitting into lines on newlines, and returns the caret position after
    /// the inserted text. One undoable step.
    /// </summary>
    public (long Line, int Column) InsertText(long line, int column, string text)
    {
        if (_lineCount == 0)
        {
            line = 0;
            _pieces.Clear();
            Reindex();
        }

        line = Math.Clamp(line, 0, Math.Max(0, _lineCount - 1));
        var current = _lineCount == 0 ? string.Empty : GetLine(line);
        column = Math.Clamp(column, 0, current.Length);

        var normalised = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var segments = normalised.Split('\n');
        var prefix = current[..column];
        var suffix = current[column..];

        if (segments.Length == 1)
        {
            Apply(line, _lineCount == 0 ? 0 : 1, [prefix + segments[0] + suffix]);
            return (line, column + segments[0].Length);
        }

        var lines = new string[segments.Length];
        lines[0] = prefix + segments[0];
        for (var i = 1; i < segments.Length - 1; i++)
        {
            lines[i] = segments[i];
        }

        lines[^1] = segments[^1] + suffix;
        Apply(line, _lineCount == 0 ? 0 : 1, lines);
        return (line + segments.Length - 1, segments[^1].Length);
    }

    /// <summary>Deletes the text between two caret positions and returns the caret at the start. One step.</summary>
    public (long Line, int Column) DeleteRange(long startLine, int startColumn, long endLine, int endColumn)
    {
        if (_lineCount == 0)
        {
            return (0, 0);
        }

        startLine = Math.Clamp(startLine, 0, _lineCount - 1);
        endLine = Math.Clamp(endLine, 0, _lineCount - 1);

        if (startLine == endLine)
        {
            var text = GetLine(startLine);
            startColumn = Math.Clamp(startColumn, 0, text.Length);
            endColumn = Math.Clamp(endColumn, startColumn, text.Length);
            if (startColumn == endColumn)
            {
                return (startLine, startColumn);
            }

            Apply(startLine, 1, [text[..startColumn] + text[endColumn..]]);
            return (startLine, startColumn);
        }

        var first = GetLine(startLine);
        var last = GetLine(endLine);
        startColumn = Math.Clamp(startColumn, 0, first.Length);
        endColumn = Math.Clamp(endColumn, 0, last.Length);
        Apply(startLine, endLine - startLine + 1, [first[..startColumn] + last[endColumn..]]);
        return (startLine, startColumn);
    }

    /// <summary>The text between two caret positions, or null if it would exceed <paramref name="maxChars"/>.</summary>
    public string? GetTextRange(long startLine, int startColumn, long endLine, int endColumn, int maxChars)
    {
        if (_lineCount == 0 || startLine > endLine || (startLine == endLine && startColumn >= endColumn))
        {
            return string.Empty;
        }

        if (startLine == endLine)
        {
            var text = GetLine(startLine);
            startColumn = Math.Clamp(startColumn, 0, text.Length);
            endColumn = Math.Clamp(endColumn, startColumn, text.Length);
            return text[startColumn..endColumn];
        }

        var builder = new System.Text.StringBuilder();
        var head = GetLine(startLine);
        builder.Append(head.AsSpan(Math.Clamp(startColumn, 0, head.Length)));
        builder.Append('\n');

        for (var i = startLine + 1; i < endLine; i++)
        {
            if (builder.Length > maxChars)
            {
                return null;
            }

            builder.Append(GetLine(i)).Append('\n');
        }

        var tail = GetLine(endLine);
        builder.Append(tail.AsSpan(0, Math.Clamp(endColumn, 0, tail.Length)));
        return builder.Length > maxChars ? null : builder.ToString();
    }

    /// <summary>Replaces a run of lines with new text. The primitive the other edits are built on.</summary>
    public void Apply(long index, long deleteCount, IReadOnlyList<string> insert)
    {
        var splice = Splice(index, deleteCount, insert);
        _undo.Push(splice);
        _redo.Clear();
        IsModified = true;
    }

    public void Undo()
    {
        if (_undo.Count == 0)
        {
            return;
        }

        var last = _undo.Pop();
        var inverse = Splice(last.Start, last.InsertedCount, last.Removed);
        _redo.Push(inverse);
        IsModified = _undo.Count > 0;
    }

    public void Redo()
    {
        if (_redo.Count == 0)
        {
            return;
        }

        var last = _redo.Pop();
        var inverse = Splice(last.Start, last.InsertedCount, last.Removed);
        _undo.Push(inverse);
        IsModified = true;
    }
}
