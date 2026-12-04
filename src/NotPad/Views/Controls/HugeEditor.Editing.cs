using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    /// <summary>
    /// Replaces <paramref name="length"/> chars at (<paramref name="line"/>, <paramref name="start"/>) with
    /// <paramref name="text"/> as one undo step, and puts the caret just after the new text.
    /// </summary>
    public void ReplaceRange(int line, int start, int length, string text)
    {
        if (_document == null || line < 0 || line >= _document.LineCount)
        {
            return;
        }

        var old = _document.GetLine(line);
        start = Math.Clamp(start, 0, old.Length);
        length = Math.Clamp(length, 0, old.Length - start);
        var suffix = old[(start + length)..];
        var parts = (old[..start] + text + suffix).ReplaceLineEndings("\n").Split('\n');

        // One splice of the line, so the whole replacement is a single undo step. Fonts move with the text around it
        // (unless the old line held a line break of its own, which splits it into more lines than the new text has).
        var segments = text.ReplaceLineEndings("\n").Split('\n');
        if (_document is InMemoryDocument { HasFormats: true } memory && segments.Length == parts.Length
            && LineFormats.Replace(memory.GetFormat(line), memory.GetFormat(line), start, start + length, old.Length, segments) is { } formats)
        {
            memory.ReplaceLines(line, 1, parts, formats);
        }
        else
        {
            _document.ReplaceLines(line, 1, parts);
        }

        var caretLine = line + parts.Length - 1;
        var caretColumn = parts[^1].Length - suffix.Length;
        AfterStructuralEdit(caretLine, caretColumn, caretLine, caretColumn);
    }

    /// <summary>
    /// Replaces the text from (<paramref name="line"/>, <paramref name="startColumn"/>) up to the caret, plus
    /// <paramref name="extraAfterCaret"/> chars after it, with <paramref name="text"/>, as one undo step; the caret ends after the new text.
    /// </summary>
    /// <remarks>No-op when the caret is not on <paramref name="line"/> or is left of <paramref name="startColumn"/>.</remarks>
    public void ReplaceBeforeCaret(long line, int startColumn, int extraAfterCaret, string text)
    {
        if (_document == null || _caretLine != line || _caretColumn < startColumn || line > int.MaxValue)
        {
            return;
        }

        ReplaceRange((int)line, startColumn, _caretColumn - startColumn + extraAfterCaret, text);
    }

    /// <summary>A step that changed only line functions keeps the folds and the view; any other re-reads the document.</summary>
    private void UndoOrRedo(bool redo)
    {
        _typingKind = TypingKind.None;
        if (_document == null || !(redo ? _document.CanRedo : _document.CanUndo))
        {
            return;
        }

        if (redo)
        {
            _document.Redo();
        }
        else
        {
            _document.Undo();
        }

        if (_document is InMemoryDocument { LastChangeTouchedText: false })
        {
            AfterFunctionChange();
            return;
        }

        // The step may have changed lines anywhere, not at the caret, which folds cannot follow: they open, as for a line command.
        _folds.Clear();
        AfterExternalMutation();
    }

    /// <summary>Inserts text at the caret, replacing any selection. One undo step.</summary>
    public void Insert(string text) => InsertText(text);

    /// <summary>
    /// Inserts text as one undo step whose undo and redo also run the given side effects, so an action
    /// bundled with the insert (moving a quick note into the text) reverses and replays together with it.
    /// In-memory notes only; a huge file can't carry the bundled action, so it falls back to a plain insert.
    /// </summary>
    public void InsertWithUndoHook(string text, Action onUndo, Action onRedo)
    {
        if (_document is not InMemoryDocument memory)
        {
            InsertText(text);
            return;
        }

        DeleteSelectionIfAny();
        _editingDocument = true;
        var (line, column) = memory.InsertText(_caretLine, _caretColumn, text, onUndo, onRedo);
        _caretLine = _anchorLine = line;
        _caretColumn = _anchorColumn = column;
        AfterMutation();
    }

    /// <summary>Replaces the current selection (or inserts at the caret when there is none).</summary>
    public void ReplaceSelection(string text) => InsertText(text);

    /// <summary>Undoes the last edit.</summary>
    public void Undo() => UndoOrRedo(redo: false);

    /// <summary>Redoes the last undone edit.</summary>
    public void Redo() => UndoOrRedo(redo: true);

    /// <summary>Indents the lines the selection touches.</summary>
    public void Indent() => IndentSelection(outdent: false);

    /// <summary>Outdents the lines the selection touches.</summary>
    public void Outdent() => IndentSelection(outdent: true);

    /// <summary>Repaints and reports an edit made straight on the document, placing the selection.</summary>
    private void AfterStructuralEdit(long anchorLine, int anchorColumn, long caretLine, int caretColumn)
    {
        // Line commands move, copy, join and reorder whole lines, which folds cannot follow: they open rather than hide the wrong lines.
        _folds.Clear();
        _rowPrefix = null;
        _foldLineCount = _document?.LineCount ?? 0;

        if (_document != null)
        {
            _anchorLine = Clamp(anchorLine, 0, Math.Max(0, _document.LineCount - 1));
            _anchorColumn = Math.Clamp(anchorColumn, 0, _document.GetLineLength(_anchorLine));
            _caretLine = Clamp(caretLine, 0, Math.Max(0, _document.LineCount - 1));
            _caretColumn = Math.Clamp(caretColumn, 0, _document.GetLineLength(_caretLine));
        }

        _highlighter?.InvalidateFrom(0);
        RecomputeGutter();
        EnsureCaretVisible();
        RestartCaret();
        Edited?.Invoke(this, EventArgs.Empty);
        CaretMoved?.Invoke(this, EventArgs.Empty);
        ViewChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>Deletes from the caret to <paramref name="target"/> as one step (Ctrl+Backspace, Ctrl+Delete).</summary>
    private void DeleteTo((long Line, int Column) target)
    {
        // Past a line's start or end the word is the line break: roll onto the neighbouring line, as MoveCaret does.
        var (line, column) = target;
        if (column < 0)
        {
            if (line == 0)
            {
                return;
            }

            line--;
            column = _document!.GetLineLength(line);
        }
        else if (column > _document!.GetLineLength(line))
        {
            if (line + 1 >= _document.LineCount)
            {
                return;
            }

            line++;
            column = 0;
        }

        if (line == _caretLine && column == _caretColumn)
        {
            return;
        }

        _anchorLine = line;
        _anchorColumn = column;
        DeleteSelectionIfAny();
        AfterMutation();
    }

    private void InsertText(string text)
    {
        _editingDocument = true;
        (long Line, int Column) end;
        if (HasSelection && _document is InMemoryDocument memory)
        {
            // One splice, so typing or pasting over a selection is one undo step.
            var (sl, sc, el, ec) = NormalisedSelection();
            end = memory.ReplaceRange(sl, sc, el, ec, text);
        }
        else
        {
            DeleteSelectionIfAny();
            end = _document!.InsertText(_caretLine, _caretColumn, text);
        }

        _caretLine = _anchorLine = end.Line;
        _caretColumn = _anchorColumn = end.Column;
        AfterMutation();
    }

    /// <summary>
    /// Enter: at the end of a line with a function, continues it (To do, In progress, In for review) or, on a blank line,
    /// clears it; at the end of a bullet line, continues or ends the list; otherwise a plain break. Each is one undo step.
    /// </summary>
    private void InsertNewLine()
    {
        if (!_listContinuation || HasSelection || _caretColumn != _document!.GetLineLength(_caretLine))
        {
            if (TrySplitBrackets())
            {
                return;
            }

            InsertText("\n" + AutoIndentFor());
            return;
        }

        if (TryContinueFunction())
        {
            return;
        }

        if (ListEditing.Continue(_document.GetLine(_caretLine)) is { } continuation)
        {
            if (continuation.EndsList)
            {
                _document.ReplaceLines(_caretLine, 1, [string.Empty]);
                SetCaret(_caretLine, 0);
                AfterMutation();
                return;
            }

            InsertText(continuation.InsertText);
            return;
        }

        InsertText("\n" + AutoIndentFor());
    }

    /// <summary>
    /// Enter between an opening bracket and its closer (<c>{|}</c>): the closer goes to its own line at the outer indent and
    /// the caret to an indented line between them.
    /// </summary>
    private bool TrySplitBrackets()
    {
        if (!NotPad.Services.EditorLook.AutoIndent || !IsCodeLanguage || HasSelection || _document == null)
        {
            return false;
        }

        var text = _document.GetLine(_caretLine);
        if (_caretColumn <= 0 || _caretColumn >= text.Length)
        {
            return false;
        }

        var open = text[_caretColumn - 1];
        var close = text[_caretColumn];
        if (!((open == '{' && close == '}') || (open == '[' && close == ']') || (open == '(' && close == ')')))
        {
            return false;
        }

        var inner = AutoIndentFor();
        var indent = 0;
        while (indent < text.Length && (text[indent] == ' ' || text[indent] == '\t'))
        {
            indent++;
        }

        var outer = text[..indent];
        InsertText("\n" + inner + "\n" + outer);
        MoveCaret((_caretLine - 1, inner.Length), extend: false);
        return true;
    }

    /// <summary>
    /// The indentation a new line starts with: the current line's leading spaces (up to the caret), plus one level when the
    /// text before the caret ends with an opening brace or bracket. Empty when auto-indent is off or there is a selection.
    /// </summary>
    private string AutoIndentFor()
    {
        if (!NotPad.Services.EditorLook.AutoIndent || _document == null || HasSelection)
        {
            return string.Empty;
        }

        var line = _document.GetLine(_caretLine);
        var upTo = Math.Min(_caretColumn, line.Length);
        var indent = 0;
        while (indent < upTo && (line[indent] == ' ' || line[indent] == '\t'))
        {
            indent++;
        }

        var before = line[..upTo].TrimEnd();
        var extra = IsCodeLanguage && before.Length > 0 && before[^1] is '{' or '[' or '(' ? new string(' ', NotPad.Services.EditorLook.IndentSize) : string.Empty;
        return line[..indent] + extra;
    }

    private void Backspace()
    {
        if (HasSelection)
        {
            DeleteSelectionIfAny();
            AfterMutation();
            return;
        }

        if (_caretColumn > 0)
        {
            // In the leading spaces, Backspace takes off one indent level (back to the previous tab stop).
            var text = _document!.GetLine(_caretLine);
            var from = ColumnBefore(text, _caretColumn);
            var to = _caretColumn;
            if (NotPad.Services.EditorLook.AutoClose && IsCodeLanguage && _caretColumn < text.Length)
            {
                var pairIndex = AUTO_OPENERS.IndexOf(text[_caretColumn - 1]);
                if (pairIndex >= 0 && text[_caretColumn] == AUTO_CLOSERS[pairIndex])
                {
                    to = _caretColumn + 1;   // Backspace inside an empty pair removes both halves
                }
            }

            if (_caretColumn <= text.Length && text.AsSpan(0, _caretColumn).IndexOfAnyExcept(' ') < 0)
            {
                from = Math.Max(0, _caretColumn - 1 - ((_caretColumn - 1) % NotPad.Services.EditorLook.IndentSize));
            }

            var (l, c) = _document.DeleteRange(_caretLine, from, _caretLine, to);
            SetCaret(l, c);
        }
        else if (_caretLine > 0)
        {
            var prevLen = _document!.GetLineLength(_caretLine - 1);
            _editingDocument = true;
            var (l, c) = _document.DeleteRange(_caretLine - 1, prevLen, _caretLine, 0);
            SetCaret(l, c);
        }
        else
        {
            return;
        }

        AfterMutation();
    }

    private void DeleteForward()
    {
        if (HasSelection)
        {
            DeleteSelectionIfAny();
            AfterMutation();
            return;
        }

        var lineLen = _document!.GetLineLength(_caretLine);
        if (_caretColumn < lineLen)
        {
            var (l, c) = _document.DeleteRange(_caretLine, _caretColumn, _caretLine, ColumnAfter(_document.GetLine(_caretLine), _caretColumn));
            SetCaret(l, c);
        }
        else if (_caretLine + 1 < _document.LineCount)
        {
            _editingDocument = true;
            var (l, c) = _document.DeleteRange(_caretLine, _caretColumn, _caretLine + 1, 0);
            SetCaret(l, c);
        }
        else
        {
            return;
        }

        AfterMutation();
    }

    private void DeleteSelectionIfAny()
    {
        if (!HasSelection)
        {
            return;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        _editingDocument = true;
        var (l, c) = _document!.DeleteRange(sl, sc, el, ec);
        SetCaret(l, c);
    }

    /// <summary>Indents or outdents the lines the selection touches, keeping them selected.</summary>
    private void IndentSelection(bool outdent)
    {
        if (_document == null)
        {
            return;
        }

        var (startLine, _, endLine, endColumn) = NormalisedSelection();

        // A selection that ends at the very start of a line does not include that line.
        var lastLine = endLine > startLine && endColumn == 0 ? endLine - 1 : endLine;

        if (outdent)
        {
            _document.OutdentLines(startLine, lastLine, NotPad.Services.EditorLook.IndentSize);
        }
        else
        {
            _document.IndentLines(startLine, lastLine, new string(' ', NotPad.Services.EditorLook.IndentSize));
        }

        _anchorLine = startLine;
        _anchorColumn = 0;
        _caretLine = lastLine;
        _caretColumn = _document.GetLineLength(lastLine);
        AfterMutation();
    }

    private void AfterMutation()
    {
        _editingDocument = false;
        _stickyCell = -1;
        // An edit shifts line numbers: folds below it move with their lines, a fold the edit touched opens.
        ShiftFoldsAfterEdit();

        // Lines above the caret are unchanged; re-tokenise from the caret down.
        _highlighter?.InvalidateFrom(Math.Min(_caretLine, _anchorLine));
        RecomputeGutter();
        EnsureCaretVisible();
        RestartCaret();
        Edited?.Invoke(this, EventArgs.Empty);
        CaretMoved?.Invoke(this, EventArgs.Empty);
        ViewChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void AfterExternalMutation()
    {
        if (_document != null)
        {
            _caretLine = Clamp(_caretLine, 0, Math.Max(0, _document.LineCount - 1));
            _caretColumn = Math.Clamp(_caretColumn, 0, _document.GetLineLength(_caretLine));
            _anchorLine = _caretLine;
            _anchorColumn = _caretColumn;
        }

        AfterMutation();
    }
}
