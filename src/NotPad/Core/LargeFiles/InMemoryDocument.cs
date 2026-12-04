using NotPad.Core.Notes;

namespace NotPad.Core.LargeFiles;

/// <summary>
/// An editable text document held entirely in memory, for a normal note whose text fits in RAM. It is
/// the small-file counterpart of <see cref="HugeTextDocument"/> and drives the same editor, so there is
/// one editor for notes and huge files alike.
/// </summary>
/// <remarks>
/// <b>Line functions ride beside the lines.</b> <c>_functions</c> holds one <see cref="LineFunction"/> per line and is
/// spliced in lockstep with <c>_lines</c> in <c>Splice</c>, the one primitive every edit, undo and redo goes through, so
/// functions follow their lines and an undo restores them. A function-only change is a splice that writes the same text
/// back with new functions: one undo step, no text change (<see cref="LastChangeTouchedText"/> is false). Splits keep the
/// function on the line that keeps the text's start, joins keep the surviving text's function, and whole-line replacements
/// go line for line unless the caller passes functions (moves, sorts and copies do). <see cref="HugeTextDocument"/> has no
/// functions, so <see cref="IEditorDocument"/> does not either.
/// </remarks>
internal sealed partial class InMemoryDocument : IEditorDocument
{
    private readonly List<string> _lines = [];
    private readonly List<LineFunction> _functions = [];

    // Fonts ride beside the lines exactly like functions: one entry per line (null = none), spliced in lockstep.
    private readonly List<LineFormat?> _formats = [];
    private int _formatCount;
    private readonly Stack<Edit> _undo = new();
    private readonly Stack<Edit> _redo = new();

    // Side effects to run when the very next edit is undone / redone. Used to keep an out-of-document action
    // (e.g. moving a quick note into the text) in step with the document's own undo, so Ctrl+Z reverses both
    // as one step. Consumed by the next Apply and cleared.
    private Action? _pendingOnUndo;

    /// <summary>The next edit is part of a typing run: it may be merged into the run's undo step.</summary>
    private bool _nextIsTyping;

    /// <summary>The next edit may join the run on top of the undo stack (false starts a new run, e.g. after a space).</summary>
    private bool _nextMerges;

    /// <summary>True while the undo stack's top is a typing run that a following keystroke can join.</summary>
    private bool _topIsTyping;
    private Action? _pendingOnRedo;

    /// <summary>
    /// The line ending this document was loaded with, re-emitted on save so a CRLF file stays CRLF. A
    /// trailing newline is represented as a real empty final line (as AvaloniaEdit did), so editing it
    /// away — or adding one — just works, and there is no separate final-newline flag to fall out of step.
    /// </summary>
    private string _newline = "\n";

    /// <summary>Character count as the text would be written out (line text + newlines). O(1), kept current.</summary>
    private long _charCount;

    /// <summary>Lines whose function is not None, kept current so "no functions" is O(1).</summary>
    private int _functionCount;

    /// <summary>Loads <paramref name="content"/> and the stored functions for it (see <see cref="LineFunctionCodec.Decode(string?, IReadOnlyList{string}, out bool)"/>).</summary>
    public InMemoryDocument(string content, string? encodedFunctions = null)
    {
        Load(content);
        LoadFunctions(encodedFunctions);
    }

    public long LineCount => _lines.Count;

    public bool IsModified { get; private set; }

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    /// <summary>The length of the text as it would be saved (line characters plus one per newline).</summary>
    public long CharCount => _charCount;

    /// <summary>How many lines have a function, O(1).</summary>
    public int FunctionCount => _functionCount;

    /// <summary>
    /// Whether the last edit, undo or redo changed the text (false for a function-only change). Set before
    /// <see cref="Changed"/> fires, so a handler can tell the two apart.
    /// </summary>
    public bool LastChangeTouchedText { get; private set; }

    /// <summary>Raised after any edit (not after a load). The tab uses it to drive autosave and word count.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised after a <c>Reset</c> put in new text, so a view drops positions that pointed into the old.</summary>
    public event EventHandler? Reloaded;

    /// <summary>The lines as held, read-only, for encoding and conversion.</summary>
    internal IReadOnlyList<string> Lines => _lines;

    /// <summary>One function per line, read-only, aligned with <see cref="Lines"/>.</summary>
    internal IReadOnlyList<LineFunction> Functions => _functions;

    /// <summary>The whole document as one string, for writing a note back to the database.</summary>
    public string GetFullText() => string.Join(_newline, _lines);

    /// <summary>
    /// A 64-bit signature of the exact saved text (FNV-1a over line characters and the newlines between
    /// them, matching <see cref="WriteTextTo"/>). Lets a caller tell "the buffer again matches the file"
    /// from "there are edits", so a manual revert reads as no changes. O(n); call on demand, not per key.
    /// </summary>
    public ulong ComputeContentHash()
    {
        const ulong offsetBasis = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var hash = offsetBasis;

        for (var i = 0; i < _lines.Count; i++)
        {
            if (i > 0)
            {
                foreach (var ch in _newline)
                {
                    hash = (hash ^ ch) * prime;
                }
            }

            foreach (var ch in _lines[i])
            {
                hash = (hash ^ ch) * prime;
            }
        }

        return hash;
    }

    /// <summary>Streams the document to a writer without building one giant string.</summary>
    public void WriteTextTo(TextWriter writer)
    {
        for (var i = 0; i < _lines.Count; i++)
        {
            if (i > 0)
            {
                writer.Write(_newline);
            }

            writer.Write(_lines[i]);
        }
    }

    /// <summary>
    /// Reloads the document from scratch: no undo history, not modified, no <see cref="Changed"/>, no functions. Raises
    /// <see cref="Reloaded"/>.
    /// </summary>
    public void Reset(string content)
    {
        Reload(content);
        Reloaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>As <see cref="Reset(string)"/>, with the stored functions for the new text (see <see cref="LineFunctionCodec.Decode(string?, IReadOnlyList{string}, out bool)"/>).</summary>
    public void Reset(string content, string? encodedFunctions)
    {
        Reload(content);
        LoadFunctions(encodedFunctions);
        Reloaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>As <see cref="Reset(string)"/>, with functions already aligned to the new text's lines (null = none).</summary>
    /// <exception cref="ArgumentException">The function count differs from the line count.</exception>
    public void Reset(string content, IReadOnlyList<LineFunction>? functions)
    {
        Reload(content);
        var mismatched = functions != null && functions.Count != _lines.Count;
        if (functions != null && !mismatched)
        {
            SetAll(functions);
        }

        // The text is replaced either way, so a view hears of it before a bad function list is refused.
        Reloaded?.Invoke(this, EventArgs.Empty);
        if (mismatched)
        {
            throw new ArgumentException(
                $"Expected one function per line ({_lines.Count}), got {functions!.Count}.", nameof(functions));
        }
    }

    /// <summary>The body of every <c>Reset</c>: the new text, no history, not modified.</summary>
    private void Reload(string content)
    {
        _undo.Clear();
        _redo.Clear();
        _topIsTyping = false;
        Load(content);
        IsModified = false;
    }

    /// <summary>Empties the document, freeing its lines (used when a tab closes).</summary>
    public void Clear() => Reset(string.Empty);

    /// <summary>Discards undo/redo history and clears the modified flag, without touching the text.</summary>
    public void ClearUndo()
    {
        _undo.Clear();
        _redo.Clear();
        _topIsTyping = false;
        IsModified = false;
    }

    public string GetLine(long index) => index >= 0 && index < _lines.Count ? _lines[(int)index] : string.Empty;

    public int GetLineLength(long index) => GetLine(index).Length;

    /// <summary>Converts a saved-text character offset to a (line, column), clamped to the document.</summary>
    public (long Line, int Column) OffsetToPosition(int offset)
    {
        if (offset <= 0)
        {
            return (0, 0);
        }

        long remaining = offset;
        for (var i = 0; i < _lines.Count; i++)
        {
            var lineLength = _lines[i].Length;
            if (remaining <= lineLength)
            {
                return (i, (int)remaining);
            }

            remaining -= lineLength + _newline.Length;
            if (remaining < 0)
            {
                return (i, lineLength);   // offset landed inside a newline sequence
            }
        }

        var last = Math.Max(0, _lines.Count - 1);
        return (last, GetLineLength(last));
    }

    /// <summary>Converts a (line, column) to a saved-text character offset, clamped to the document.</summary>
    public int PositionToOffset(long line, int column)
    {
        line = Math.Clamp(line, 0, Math.Max(0, _lines.Count - 1));
        long offset = 0;
        for (var i = 0; i < line; i++)
        {
            offset += _lines[i].Length + _newline.Length;
        }

        offset += Math.Clamp(column, 0, GetLineLength(line));
        return (int)Math.Clamp(offset, 0, _charCount);
    }

    public string? GetTextRange(long startLine, int startColumn, long endLine, int endColumn, int maxChars)
    {
        if (_lines.Count == 0 || startLine > endLine || (startLine == endLine && startColumn >= endColumn))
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
        builder.Append(head.AsSpan(Math.Clamp(startColumn, 0, head.Length))).Append('\n');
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

    public (long Line, int Column) InsertText(long line, int column, string text)
    {
        line = Math.Clamp(line, 0, _lines.Count - 1);
        var current = GetLine(line);
        column = Math.Clamp(column, 0, current.Length);

        var segments = Normalise(text).Split('\n');
        var prefix = current[..column];
        var suffix = current[column..];

        var formats = _formatCount > 0
            ? LineFormats.Replace(GetFormat(line), GetFormat(line), column, column, current.Length, segments)
            : null;
        if (segments.Length == 1)
        {
            Apply(line, 1, [prefix + segments[0] + suffix], null, formats);
            return (line, column + segments[0].Length);
        }

        var lines = new string[segments.Length];
        lines[0] = prefix + segments[0];
        for (var i = 1; i < segments.Length - 1; i++)
        {
            lines[i] = segments[i];
        }

        lines[^1] = segments[^1] + suffix;

        // A split keeps the function on the upper line, except where only indentation stays before the caret and text
        // follows it: the text (and so the function) moves down to the last new line, as for ReplaceRange. The other
        // new lines have none.
        var functions = new LineFunction[segments.Length];
        var function = GetFunction(line);
        if (string.IsNullOrWhiteSpace(prefix) && !string.IsNullOrWhiteSpace(suffix))
        {
            functions[^1] = function;
        }
        else
        {
            functions[0] = function;
        }

        Apply(line, 1, lines, functions, formats);
        return (line + segments.Length - 1, segments[^1].Length);
    }

    public (long Line, int Column) DeleteRange(long startLine, int startColumn, long endLine, int endColumn)
    {
        startLine = Math.Clamp(startLine, 0, _lines.Count - 1);
        endLine = Math.Clamp(endLine, 0, _lines.Count - 1);

        if (startLine == endLine)
        {
            var text = GetLine(startLine);
            startColumn = Math.Clamp(startColumn, 0, text.Length);
            endColumn = Math.Clamp(endColumn, startColumn, text.Length);
            if (startColumn == endColumn)
            {
                return (startLine, startColumn);
            }

            var lineFormats = _formatCount > 0
                ? LineFormats.Replace(GetFormat(startLine), GetFormat(startLine), startColumn, endColumn, text.Length, [string.Empty])
                : null;
            Apply(startLine, 1, [text[..startColumn] + text[endColumn..]], null, lineFormats);
            return (startLine, startColumn);
        }

        var first = GetLine(startLine);
        var last = GetLine(endLine);
        startColumn = Math.Clamp(startColumn, 0, first.Length);
        endColumn = Math.Clamp(endColumn, 0, last.Length);
        Apply(
            startLine,
            (int)(endLine - startLine + 1),
            [first[..startColumn] + last[endColumn..]],
            [JoinFunction(startLine, startColumn, endLine, endColumn, last.Length)],
            RangeFormats(startLine, endLine, startColumn, endColumn, last.Length, [string.Empty]));
        return (startLine, startColumn);
    }

    public void IndentLines(long startLine, long endLine, string indent)
    {
        startLine = Math.Clamp(startLine, 0, _lines.Count - 1);
        endLine = Math.Clamp(endLine, startLine, _lines.Count - 1);
        var count = (int)(endLine - startLine + 1);
        var lines = new string[count];
        var formats = _formatCount > 0 ? new LineFormat?[count] : null;
        for (var i = 0; i < count; i++)
        {
            lines[i] = indent + GetLine(startLine + i);
            if (formats != null)
            {
                formats[i] = LineFormats.Indent(GetFormat(startLine + i), indent.Length, lines[i].Length);
            }
        }

        Apply(startLine, count, lines, null, formats);
    }

    public void OutdentLines(long startLine, long endLine, int spaces)
    {
        startLine = Math.Clamp(startLine, 0, _lines.Count - 1);
        endLine = Math.Clamp(endLine, startLine, _lines.Count - 1);
        var count = (int)(endLine - startLine + 1);
        var lines = new string[count];
        var formats = _formatCount > 0 ? new LineFormat?[count] : null;
        for (var i = 0; i < count; i++)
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
            if (formats != null)
            {
                formats[i] = LineFormats.Outdent(GetFormat(startLine + i), remove, lines[i].Length);
            }
        }

        Apply(startLine, count, lines, null, formats);
    }

    /// <summary>Replaces a run of whole lines with new ones, as one undoable step.</summary>
    /// <remarks>
    /// Functions go line for line where the counts allow it: the same count keeps every one, one line becoming several
    /// keeps it on the first, several becoming one keep the first among them, and lines past the old ones have none.
    /// </remarks>
    public void ReplaceLines(long startLine, long count, IReadOnlyList<string> newLines) =>
        Apply(startLine, (int)count, newLines, null);

    /// <summary>Replaces a run of whole lines with new ones and their fonts (null for none), as one undoable step.</summary>
    /// <remarks>
    /// For callers that rewrite part of a line, which only they can map the fonts through. Functions go as for
    /// <see cref="ReplaceLines(long, long, IReadOnlyList{string})"/>.
    /// </remarks>
    /// <exception cref="ArgumentException">The font count differs from the line count.</exception>
    public void ReplaceLines(long startLine, long count, IReadOnlyList<string> newLines, IReadOnlyList<LineFormat?> newFormats)
    {
        if (newFormats.Count != newLines.Count)
        {
            throw new ArgumentException(
                $"Expected one font entry per new line ({newLines.Count}), got {newFormats.Count}.", nameof(newFormats));
        }

        Apply(startLine, (int)count, newLines, null, newFormats);
    }

    /// <summary>Replaces a run of whole lines with new ones and their functions, as one undoable step.</summary>
    /// <remarks>For callers that move, copy or sort lines, which only they can tell apart.</remarks>
    /// <exception cref="ArgumentException">The function count differs from the line count.</exception>
    public void ReplaceLines(long startLine, long count, IReadOnlyList<string> newLines, IReadOnlyList<LineFunction> newFunctions)
    {
        if (newFunctions.Count != newLines.Count)
        {
            throw new ArgumentException(
                $"Expected one function per new line ({newLines.Count}), got {newFunctions.Count}.", nameof(newFunctions));
        }

        Apply(startLine, (int)count, newLines, newFunctions);
    }

    /// <summary>
    /// Replaces the range with <paramref name="segments"/> (one per line) and their functions as one undo step, for a
    /// paste of Copy with Functions. Returns the position after the inserted text.
    /// </summary>
    /// <remarks>
    /// A segment's own function wins. Where it has none, the first line keeps the start line's function when non-blank
    /// text stays before the range, and the last line takes the end line's function when only text after the range
    /// remains on it (it follows its text, as for a split). A single segment with none uses the join rule.
    /// </remarks>
    /// <exception cref="ArgumentException">The lists are empty or differ in length.</exception>
    public (long Line, int Column) ReplaceRange(
        long startLine,
        int startColumn,
        long endLine,
        int endColumn,
        IReadOnlyList<string> segments,
        IReadOnlyList<LineFunction> segmentFunctions)
    {
        if (segments.Count == 0 || segmentFunctions.Count != segments.Count)
        {
            throw new ArgumentException("Expected one function per segment, and at least one segment.", nameof(segmentFunctions));
        }

        startLine = Math.Clamp(startLine, 0, _lines.Count - 1);
        endLine = Math.Clamp(endLine, startLine, _lines.Count - 1);
        var first = GetLine(startLine);
        var last = GetLine(endLine);
        startColumn = Math.Clamp(startColumn, 0, first.Length);
        endColumn = Math.Clamp(endColumn, startLine == endLine ? startColumn : 0, last.Length);

        var prefix = first[..startColumn];
        var suffix = last[endColumn..];
        var count = segments.Count;
        var lines = new string[count];
        var functions = new LineFunction[count];

        if (count == 1)
        {
            lines[0] = prefix + segments[0] + suffix;
            functions[0] = segmentFunctions[0] != LineFunction.None
                ? segmentFunctions[0]
                : JoinFunction(startLine, startColumn, endLine, endColumn, last.Length);
        }
        else
        {
            lines[0] = prefix + segments[0];
            for (var i = 1; i < count - 1; i++)
            {
                lines[i] = segments[i];
                functions[i] = segmentFunctions[i];
            }

            lines[^1] = segments[^1] + suffix;
            var prefixBlank = string.IsNullOrWhiteSpace(prefix);
            functions[0] = segmentFunctions[0] != LineFunction.None
                ? segmentFunctions[0]
                : prefixBlank ? LineFunction.None : GetFunction(startLine);
            functions[^1] = segmentFunctions[^1] != LineFunction.None
                ? segmentFunctions[^1]
                : prefixBlank && !string.IsNullOrWhiteSpace(suffix) ? GetFunction(endLine) : LineFunction.None;
        }

        Apply(
            startLine,
            (int)(endLine - startLine + 1),
            lines,
            functions,
            RangeFormats(startLine, endLine, startColumn, endColumn, last.Length, segments));
        return count == 1
            ? (startLine, startColumn + segments[0].Length)
            : (startLine + count - 1, segments[^1].Length);
    }

    /// <summary>
    /// Replaces the range with <paramref name="text"/> as one undo step, so typing or pasting over a selection is undone
    /// at once. Returns the position after the inserted text.
    /// </summary>
    /// <remarks>Functions follow the rules of the overload that takes segments, with no segment carrying one.</remarks>
    public (long Line, int Column) ReplaceRange(long startLine, int startColumn, long endLine, int endColumn, string text)
    {
        var segments = Normalise(text).Split('\n');
        return ReplaceRange(startLine, startColumn, endLine, endColumn, segments, new LineFunction[segments.Length]);
    }

    /// <summary>
    /// Loads text into the line list, detecting the newline. A trailing newline becomes a real empty
    /// final line, so the number of lines is one more than the number of line breaks. Every line starts with no function.
    /// </summary>
    private void Load(string content)
    {
        _lines.Clear();
        _newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        _lines.AddRange(Normalise(content).Split('\n'));
        if (_lines.Count == 0)
        {
            _lines.Add(string.Empty);
        }

        _functions.Clear();
        _functions.AddRange(Enumerable.Repeat(LineFunction.None, _lines.Count));
        _functionCount = 0;
        _formats.Clear();
        _formats.AddRange(Enumerable.Repeat<LineFormat?>(null, _lines.Count));
        _formatCount = 0;
        RecomputeCharCount();
    }

    private void RecomputeCharCount()
    {
        long total = 0;
        foreach (var line in _lines)
        {
            total += line.Length;
        }

        _charCount = total + (long)(_lines.Count - 1) * _newline.Length;
    }

    private static string Normalise(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');
}
