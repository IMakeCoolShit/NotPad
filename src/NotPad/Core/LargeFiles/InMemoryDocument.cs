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
internal sealed class InMemoryDocument : IEditorDocument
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

    /// <summary>True when some line has a font, O(1).</summary>
    public bool HasFormats => _formatCount > 0;

    /// <summary>Raised after <see cref="LoadFormats"/> put stored fonts in (not an edit: no undo, not modified).</summary>
    public event EventHandler? FormatsLoaded;

    /// <summary>The fonts of line <paramref name="index"/>, or null for none.</summary>
    public LineFormat? GetFormat(long index) =>
        _formatCount > 0 && index >= 0 && index < _formats.Count ? _formats[(int)index] : null;

    /// <summary>The fonts in their stored form, or null when there are none.</summary>
    public string? EncodeFormats() => _formatCount == 0 ? null : LineFormats.Encode(_lines, _formats);

    /// <summary>Puts stored fonts on the current lines (see <see cref="LineFormats.Decode"/>), replacing any. Not an edit.</summary>
    public void LoadFormats(string? encoded)
    {
        var formats = LineFormats.Decode(encoded, _lines);
        _formatCount = 0;
        for (var i = 0; i < _formats.Count; i++)
        {
            _formats[i] = formats?[i];
            if (_formats[i] != null)
            {
                _formatCount++;
            }
        }

        FormatsLoaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Sets the fonts of the lines from <paramref name="startLine"/> on, one per entry, as one undo step that leaves the
    /// text alone. False, with no step, when nothing changes.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The run does not fit in the document.</exception>
    public bool SetFormats(long startLine, IReadOnlyList<LineFormat?> formats)
    {
        if (startLine < 0 || startLine + formats.Count > _lines.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(startLine), "The lines to set are outside the document.");
        }

        var start = (int)startLine;
        var changed = false;
        for (var i = 0; i < formats.Count && !changed; i++)
        {
            changed = !LineFormat.Same(_formats[start + i], formats[i]);
        }

        if (!changed)
        {
            return false;
        }

        Apply(start, formats.Count, _lines.GetRange(start, formats.Count), _functions.GetRange(start, formats.Count), formats);
        return true;
    }

    /// <summary>The lines as held, read-only, for encoding and conversion.</summary>
    internal IReadOnlyList<string> Lines => _lines;

    /// <summary>One function per line, read-only, aligned with <see cref="Lines"/>.</summary>
    internal IReadOnlyList<LineFunction> Functions => _functions;

    /// <summary>The whole document as one string, for writing a note back to the database.</summary>
    public string GetFullText() => string.Join(_newline, _lines);

    /// <summary>The function of line <paramref name="index"/>, or None outside the document.</summary>
    public LineFunction GetFunction(long index) =>
        index >= 0 && index < _functions.Count ? _functions[(int)index] : LineFunction.None;

    /// <summary>The functions in their stored form, or null when there are none (no work then).</summary>
    public string? EncodeFunctions() => _functionCount == 0 ? null : LineFunctionCodec.Encode(_lines, _functions);

    /// <summary>True when <paramref name="functions"/> (null = all None) equals the current functions line for line.</summary>
    public bool HasSameFunctions(IReadOnlyList<LineFunction>? functions)
    {
        if (functions == null)
        {
            return _functionCount == 0;
        }

        if (functions.Count != _functions.Count)
        {
            return false;
        }

        for (var i = 0; i < functions.Count; i++)
        {
            if (functions[i] != _functions[i])
            {
                return false;
            }
        }

        return true;
    }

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

    /// <summary>Reloads the document from scratch: no undo history, not modified, no <see cref="Changed"/>, no functions.</summary>
    public void Reset(string content)
    {
        _undo.Clear();
        _redo.Clear();
        _topIsTyping = false;
        Load(content);
        IsModified = false;
    }

    /// <summary>As <see cref="Reset(string)"/>, with the stored functions for the new text (see <see cref="LineFunctionCodec.Decode(string?, IReadOnlyList{string}, out bool)"/>).</summary>
    public void Reset(string content, string? encodedFunctions)
    {
        Reset(content);
        LoadFunctions(encodedFunctions);
    }

    /// <summary>As <see cref="Reset(string)"/>, with functions already aligned to the new text's lines (null = none).</summary>
    /// <exception cref="ArgumentException">The function count differs from the line count.</exception>
    public void Reset(string content, IReadOnlyList<LineFunction>? functions)
    {
        Reset(content);
        if (functions == null)
        {
            return;
        }

        if (functions.Count != _lines.Count)
        {
            throw new ArgumentException(
                $"Expected one function per line ({_lines.Count}), got {functions.Count}.", nameof(functions));
        }

        SetAll(functions);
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
            _formatCount > 0
                ? LineFormats.Replace(GetFormat(startLine), GetFormat(endLine), startColumn, endColumn, last.Length, [string.Empty])
                : null);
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
    /// Sets the functions of the lines from <paramref name="startLine"/> on, one per entry, as one undo step that leaves
    /// the text alone. False, with no step, when every line already has its function.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The run does not fit in the document.</exception>
    public bool SetFunctions(long startLine, IReadOnlyList<LineFunction> functions)
    {
        if (startLine < 0 || startLine + functions.Count > _lines.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(startLine), "The lines to set are outside the document.");
        }

        var start = (int)startLine;
        var changed = false;
        for (var i = 0; i < functions.Count && !changed; i++)
        {
            changed = _functions[start + i] != functions[i];
        }

        if (!changed)
        {
            return false;
        }

        Apply(start, functions.Count, _lines.GetRange(start, functions.Count), functions);
        return true;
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
            _formatCount > 0 ? LineFormats.Replace(GetFormat(startLine), GetFormat(endLine), startColumn, endColumn, last.Length, segments) : null);
        return count == 1
            ? (startLine, startColumn + segments[0].Length)
            : (startLine + count - 1, segments[^1].Length);
    }

    /// <summary>
    /// Marks the next edit as one keystroke of typing. Consecutive keystrokes on one line become one undo step, so undo
    /// takes back a word, not a letter. <paramref name="mergeWithPrevious"/> false starts a new step.
    /// </summary>
    public void MarkNextEditAsTyping(bool mergeWithPrevious)
    {
        _nextIsTyping = true;
        _nextMerges = mergeWithPrevious;
    }

    /// <summary>Drops a typing mark that no edit used (a keystroke that changed nothing).</summary>
    public void ClearTypingMark()
    {
        _nextIsTyping = false;
        _nextMerges = false;
    }

    public void Undo()
    {
        _topIsTyping = false;
        if (_undo.Count == 0)
        {
            return;
        }

        var last = _undo.Pop();

        // The inverse edit carries the same hooks so a later redo can fire OnRedo.
        var inverse = Splice(last.Start, last.InsertedCount, last.Removed, last.RemovedFunctions, last.RemovedFormats)
            with { OnUndo = last.OnUndo, OnRedo = last.OnRedo };
        _redo.Push(inverse);
        IsModified = _undo.Count > 0;
        LastChangeTouchedText = last.TextChanged;
        Changed?.Invoke(this, EventArgs.Empty);
        last.OnUndo?.Invoke();
    }

    public void Redo()
    {
        _topIsTyping = false;
        if (_redo.Count == 0)
        {
            return;
        }

        var last = _redo.Pop();
        var inverse = Splice(last.Start, last.InsertedCount, last.Removed, last.RemovedFunctions, last.RemovedFormats)
            with { OnUndo = last.OnUndo, OnRedo = last.OnRedo };
        _undo.Push(inverse);
        IsModified = true;
        LastChangeTouchedText = last.TextChanged;
        Changed?.Invoke(this, EventArgs.Empty);
        last.OnRedo?.Invoke();
    }

    /// <summary>
    /// Inserts text like <see cref="InsertText(long,int,string)"/>, but records side effects to run when this
    /// specific edit is undone (<paramref name="onUndo"/>) or redone (<paramref name="onRedo"/>), so an
    /// out-of-document action bundled with the insert reverses and replays as one undo step.
    /// </summary>
    public (long Line, int Column) InsertText(long line, int column, string text, Action? onUndo, Action? onRedo)
    {
        _pendingOnUndo = onUndo;
        _pendingOnRedo = onRedo;
        try
        {
            return InsertText(line, column, text);
        }
        finally
        {
            _pendingOnUndo = null;
            _pendingOnRedo = null;
        }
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

    /// <summary>Applies stored functions to the freshly loaded lines; entries that no longer match are moved or dropped.</summary>
    private void LoadFunctions(string? encodedFunctions)
    {
        var functions = LineFunctionCodec.Decode(encodedFunctions, _lines, out _);
        if (functions != null)
        {
            SetAll(functions);
        }
    }

    private void SetAll(IReadOnlyList<LineFunction> functions)
    {
        _functionCount = 0;
        for (var i = 0; i < functions.Count; i++)
        {
            _functions[i] = functions[i];
            if (functions[i] != LineFunction.None)
            {
                _functionCount++;
            }
        }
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

    /// <summary>One undo step: splices the lines with <paramref name="functions"/> or, when null, the line-for-line default.</summary>
    private void Apply(
        long start,
        int deleteCount,
        IReadOnlyList<string> insert,
        IReadOnlyList<LineFunction>? functions,
        IReadOnlyList<LineFormat?>? formats = null)
    {
        var index = (int)Math.Clamp(start, 0, _lines.Count);
        deleteCount = Math.Clamp(deleteCount, 0, _lines.Count - index);
        // With no function in the note, the default is all None: Splice takes null for that, with no array.
        if (functions == null && _functionCount > 0)
        {
            functions = DefaultFunctions(index, deleteCount, insert.Count);
        }

        if (formats == null && _formatCount > 0)
        {
            formats = DefaultFormats(index, deleteCount, insert);
        }

        var inverse = Splice(index, deleteCount, insert, functions, formats) with { OnUndo = _pendingOnUndo, OnRedo = _pendingOnRedo };
        var typing = _nextIsTyping && IsSingleLineTextEdit(inverse);
        var merges = typing && _nextMerges && _topIsTyping && _undo.Count > 0
            && IsSingleLineTextEdit(_undo.Peek()) && _undo.Peek().Start == inverse.Start;
        _nextIsTyping = false;
        _nextMerges = false;

        // A merged keystroke keeps the run's step: undoing it restores the line as it was before the run began.
        if (!merges)
        {
            _undo.Push(inverse);
        }

        _topIsTyping = typing;
        _redo.Clear();
        IsModified = true;
        LastChangeTouchedText = inverse.TextChanged;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The functions for <paramref name="newCount"/> lines replacing <paramref name="deleteCount"/> lines at
    /// <paramref name="index"/>, when the caller does not say: line for line for the lines both sides have, none past
    /// them, and several lines collapsed into one keep the first function among them.
    /// </summary>
    private LineFunction[] DefaultFunctions(int index, int deleteCount, int newCount)
    {
        var functions = new LineFunction[newCount];
        if (newCount == 0 || deleteCount == 0 || _functionCount == 0)
        {
            return functions;
        }

        if (newCount == 1 && deleteCount > 1)
        {
            for (var i = 0; i < deleteCount; i++)
            {
                if (_functions[index + i] != LineFunction.None)
                {
                    functions[0] = _functions[index + i];
                    break;
                }
            }

            return functions;
        }

        var shared = Math.Min(newCount, deleteCount);
        for (var i = 0; i < shared; i++)
        {
            functions[i] = _functions[index + i];
        }

        return functions;
    }

    /// <summary>
    /// The fonts for whole lines replacing others, when the caller does not say (moves, sorts, duplicates, case changes,
    /// trims): a line whose text is unchanged keeps its fonts, a line whose text moved takes them along, and otherwise
    /// lines go line for line, cut to their new length. Several lines joined into one keep the first's.
    /// </summary>
    private LineFormat?[] DefaultFormats(int index, int deleteCount, IReadOnlyList<string> insert)
    {
        var result = new LineFormat?[insert.Count];
        var used = new bool[deleteCount];
        var placed = new bool[insert.Count];
        var shared = Math.Min(deleteCount, insert.Count);
        for (var i = 0; i < shared; i++)
        {
            if (string.Equals(_lines[index + i], insert[i], StringComparison.Ordinal))
            {
                result[i] = _formats[index + i];
                used[i] = placed[i] = true;
            }
        }

        Dictionary<string, Queue<int>>? byText = null;
        for (var i = 0; i < deleteCount; i++)
        {
            if (!used[i] && _formats[index + i] != null)
            {
                byText ??= new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
                if (!byText.TryGetValue(_lines[index + i], out var queue))
                {
                    byText[_lines[index + i]] = queue = new Queue<int>();
                }

                queue.Enqueue(i);
            }
        }

        if (byText == null)
        {
            return result;
        }

        for (var i = 0; i < insert.Count; i++)
        {
            if (!placed[i] && byText.TryGetValue(insert[i], out var queue) && queue.Count > 0)
            {
                var from = queue.Dequeue();
                result[i] = _formats[index + from];
                used[from] = placed[i] = true;
            }
        }

        if (insert.Count == 1 && deleteCount > 1 && !placed[0])
        {
            for (var i = 0; i < deleteCount; i++)
            {
                if (_formats[index + i] is { } format)
                {
                    result[0] = LineFormats.Normalize(format.Line, format.Runs, insert[0].Length);
                    break;
                }
            }

            return result;
        }

        for (var i = 0; i < shared; i++)
        {
            if (!placed[i] && !used[i] && _formats[index + i] is { } format)
            {
                result[i] = LineFormats.Normalize(format.Line, format.Runs, insert[i].Length);
            }
        }

        return result;
    }

    /// <summary>
    /// The function of the line a join leaves. Only a side that keeps text in the joined line can give its function: the
    /// upper line when text stays before the range, the lower line when text stays after it. The upper line's comes
    /// first, unless it keeps no text; with neither side eligible (a whole line deleted) the result has none, so a
    /// deleted line's function never lands on its neighbour. Lines between lose theirs.
    /// </summary>
    private LineFunction JoinFunction(long startLine, int startColumn, long endLine, int endColumn, int endLineLength)
    {
        var upper = startColumn > 0 ? GetFunction(startLine) : LineFunction.None;
        var lower = endColumn < endLineLength ? GetFunction(endLine) : LineFunction.None;
        return upper != LineFunction.None ? upper : lower;
    }

    /// <summary>Replaces a run of lines and their functions, and returns the inverse edit (for undo).</summary>
    /// <param name="insertFunctions">One per inserted line, or null for none.</param>
    private Edit Splice(
        long start,
        int deleteCount,
        IReadOnlyList<string> insert,
        IReadOnlyList<LineFunction>? insertFunctions,
        IReadOnlyList<LineFormat?>? insertFormats)
    {
        var index = (int)Math.Clamp(start, 0, _lines.Count);
        deleteCount = Math.Clamp(deleteCount, 0, _lines.Count - index);

        var removed = new string[deleteCount];
        LineFunction[]? removedFunctions = null;
        LineFormat?[]? removedFormats = null;
        var textChanged = deleteCount != insert.Count;
        for (var i = 0; i < deleteCount; i++)
        {
            removed[i] = _lines[index + i];
            if (!textChanged && !string.Equals(removed[i], insert[i], StringComparison.Ordinal))
            {
                textChanged = true;
            }

            var function = _functions[index + i];
            if (function != LineFunction.None)
            {
                removedFunctions ??= new LineFunction[deleteCount];
                removedFunctions[i] = function;
                _functionCount--;
            }

            if (_formats[index + i] is { } format)
            {
                removedFormats ??= new LineFormat?[deleteCount];
                removedFormats[i] = format;
                _formatCount--;
            }
        }

        if (deleteCount == insert.Count)
        {
            // Line for line (a keystroke, a function change): assign in place instead of shifting the tail twice.
            for (var i = 0; i < deleteCount; i++)
            {
                _lines[index + i] = insert[i];
                _functions[index + i] = insertFunctions == null ? LineFunction.None : insertFunctions[i];
                _formats[index + i] = insertFormats?[i];
            }
        }
        else
        {
            _lines.RemoveRange(index, deleteCount);
            _lines.InsertRange(index, insert);
            _functions.RemoveRange(index, deleteCount);
            if (insertFunctions == null)
            {
                _functions.InsertRange(index, Enumerable.Repeat(LineFunction.None, insert.Count));
            }
            else
            {
                _functions.InsertRange(index, insertFunctions);
            }

            _formats.RemoveRange(index, deleteCount);
            _formats.InsertRange(index, insertFormats ?? Enumerable.Repeat<LineFormat?>(null, insert.Count));
        }

        if (insertFormats != null)
        {
            foreach (var format in insertFormats)
            {
                if (format != null)
                {
                    _formatCount++;
                }
            }
        }

        if (insertFunctions != null)
        {
            foreach (var function in insertFunctions)
            {
                if (function != LineFunction.None)
                {
                    _functionCount++;
                }
            }
        }

        if (_lines.Count == 0)
        {
            _lines.Add(string.Empty);
            _functions.Add(LineFunction.None);
            _formats.Add(null);
        }

        RecomputeCharCount();
        return new Edit(index, insert.Count, removed, removedFunctions, textChanged, removedFormats);
    }

    private static bool IsSingleLineTextEdit(Edit edit) =>
        edit.TextChanged && edit.InsertedCount == 1 && edit.Removed.Count == 1 && edit.OnUndo == null && edit.OnRedo == null;

    /// <summary>One undo step: the inverse splice of an edit.</summary>
    /// <param name="RemovedFunctions">The functions of <paramref name="Removed"/>, or null when all were None.</param>
    /// <param name="TextChanged">False when the splice changed only functions or fonts.</param>
    /// <param name="RemovedFormats">The fonts of <paramref name="Removed"/>, or null when none had any.</param>
    private readonly record struct Edit(
        long Start,
        int InsertedCount,
        IReadOnlyList<string> Removed,
        IReadOnlyList<LineFunction>? RemovedFunctions,
        bool TextChanged,
        IReadOnlyList<LineFormat?>? RemovedFormats = null,
        Action? OnUndo = null,
        Action? OnRedo = null);
}
