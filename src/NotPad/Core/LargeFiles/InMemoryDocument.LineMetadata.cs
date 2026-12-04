using NotPad.Core.Notes;

namespace NotPad.Core.LargeFiles;

internal sealed partial class InMemoryDocument
{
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
    /// The fonts of the lines that replace a range (see <see cref="LineFormats.Replace"/>), or null when the note has none.
    /// End lines without fonts give lines without fonts: the whole-line default would hand on a deleted middle line's.
    /// </summary>
    private LineFormat?[]? RangeFormats(
        long startLine,
        long endLine,
        int startColumn,
        int endColumn,
        int lastLength,
        IReadOnlyList<string> segments) =>
        _formatCount == 0
            ? null
            : LineFormats.Replace(GetFormat(startLine), GetFormat(endLine), startColumn, endColumn, lastLength, segments)
                ?? new LineFormat?[segments.Count];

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
}
