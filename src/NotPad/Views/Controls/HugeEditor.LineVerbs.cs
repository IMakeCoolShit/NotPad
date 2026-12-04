namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    /// <summary>Moves the lines the selection touches up or down one line, keeping them selected.</summary>
    public void MoveSelectedLines(bool up)
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        var (newStart, newEnd) = LineOps.MoveLines(_document, start, end, up);
        AfterStructuralEdit(newStart, 0, newEnd, _document.GetLineLength(newEnd));
    }

    /// <summary>Copies the selected lines directly below and selects the copy.</summary>
    public void DuplicateSelectedLines()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        var (copyStart, copyEnd) = LineOps.DuplicateLines(_document, start, end);
        AfterStructuralEdit(copyStart, 0, copyEnd, _document.GetLineLength(copyEnd));
    }

    /// <summary>Deletes the selected lines and puts the caret where they were.</summary>
    public void DeleteSelectedLines()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        var caret = LineOps.DeleteLines(_document, start, end);
        AfterStructuralEdit(caret, 0, caret, 0);
    }

    /// <summary>Joins the selected lines (or the caret line with the next) with one space.</summary>
    public void JoinSelectedLines()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        LineOps.JoinLines(_document, start, end);
        AfterStructuralEdit(start, 0, start, _document.GetLineLength(start));
    }

    /// <summary>Sorts the selected lines (or the whole document when one line is selected).</summary>
    public void SortSelectedLines()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        LineOps.SortLines(_document, start, end);
        AfterStructuralEdit(_anchorLine, _anchorColumn, _caretLine, _caretColumn);
    }

    /// <summary>Drops repeated lines from the selection (or the whole document when one line is selected).</summary>
    public int RemoveDuplicateSelectedLines()
    {
        if (_document == null)
        {
            return 0;
        }

        var (start, end) = SelectedLineRange;
        var removed = LineOps.RemoveDuplicateLines(_document, start, end);
        if (removed > 0)
        {
            var caretLine = Math.Min(_caretLine, _document.LineCount - 1);
            AfterStructuralEdit(caretLine, 0, caretLine, 0);
        }

        return removed;
    }

    /// <summary>Removes trailing whitespace from every line.</summary>
    public void TrimTrailingWhitespace()
    {
        if (_document == null)
        {
            return;
        }

        LineOps.TrimTrailingWhitespace(_document);
        AfterStructuralEdit(_anchorLine, _anchorColumn, _caretLine, _caretColumn);
    }

    /// <summary>Toggles a line-comment prefix on the selected lines.</summary>
    public void ToggleLineComment(string prefix)
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        LineOps.ToggleLinePrefix(_document, start, end, prefix);
        AfterStructuralEdit(start, 0, end, _document.GetLineLength(end));
    }

    /// <summary>Rewrites the selection (or the word at the caret) in the given case.</summary>
    public void ChangeSelectionCase(LineOps.CaseMode mode)
    {
        if (_document == null)
        {
            return;
        }

        if (HasSelection)
        {
            var text = GetSelectedText(COPY_CHAR_LIMIT);
            if (text != null)
            {
                InsertText(LineOps.ChangeCase(text, mode));
            }

            return;
        }

        var lineText = _document.GetLine(_caretLine);
        var (start, length) = LineOps.WordAt(lineText, _caretColumn);
        if (length == 0)
        {
            return;
        }

        var word = lineText.Substring(start, length);
        _anchorLine = _caretLine;
        _anchorColumn = start;
        _caretColumn = start + length;
        InsertText(LineOps.ChangeCase(word, mode));
    }

    /// <summary>Renames <c>[oldName]</c> attachment links to <c>[newName]</c>. Returns how many changed.</summary>
    public int RenameAttachmentLinks(string oldName, string newName)
    {
        if (_document == null)
        {
            return 0;
        }

        var count = LineOps.RenameLinks(_document, oldName, newName);
        if (count > 0)
        {
            AfterStructuralEdit(_anchorLine, _anchorColumn, _caretLine, _caretColumn);
        }

        return count;
    }
}
