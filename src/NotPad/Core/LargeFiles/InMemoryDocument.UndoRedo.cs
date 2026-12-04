using NotPad.Core.Notes;

namespace NotPad.Core.LargeFiles;

internal sealed partial class InMemoryDocument
{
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

        // A document always has a line. The padding counts as inserted, so the undo replaces it instead of adding to it.
        var inserted = insert.Count;
        if (_lines.Count == 0)
        {
            _lines.Add(string.Empty);
            _functions.Add(LineFunction.None);
            _formats.Add(null);
            inserted++;
        }

        RecomputeCharCount();
        return new Edit(index, inserted, removed, removedFunctions, textChanged, removedFormats);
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
