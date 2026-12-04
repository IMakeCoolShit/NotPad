using Avalonia;
using NotPad.Core.LargeFiles;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    /// <summary>The cell Up/Down aim for, kept across short lines so the caret comes back to where it was; -1 when unset.</summary>
    private double _stickyCell = -1;

    private const int BRACKET_SCAN_LINES = 2000;

    /// <summary>The caret's rectangle in this control's coordinates, or null when the caret line is scrolled out of view.</summary>
    public Rect? GetCaretBounds()
    {
        if (_document == null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return null;
        }

        if (TopOfDisplay(CaretRow) is not { } y)
        {
            return null;
        }

        var x = _gutterWidth + TEXT_PADDING - _horizontalOffset + CaretCellInRow * _charWidth;
        if (x < _gutterWidth || x > Bounds.Width)
        {
            return null;
        }

        return new Rect(x, y, 1, RowHeightOfDoc(_caretLine));
    }

    /// <summary>Scrolls so the given line is the first visible one.</summary>
    public void ScrollToLine(long line)
    {
        _firstVisibleLine = Clamp(line, 0, MaxFirstLine());
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Puts the caret at a document position and the given document line at the top, without the usual caret reveal,
    /// so Back returns to the view the user left rather than to one scrolled around the caret. Both are clamped.
    /// </summary>
    /// <remarks>A line inside a fold maps to the fold's header. The vertical offset does not depend on the viewport, so
    /// this works before the first layout too; the pending reveal is cancelled so the first render does not undo it.</remarks>
    public void RestoreView(long caretLine, int caretColumn, long firstDocumentLine)
    {
        if (_document == null)
        {
            return;
        }

        var lastLine = Math.Max(0, _document.LineCount - 1);
        _caretLine = Clamp(caretLine, 0, lastLine);
        _caretColumn = Math.Clamp(caretColumn, 0, _document.GetLineLength(_caretLine));
        _anchorLine = _caretLine;
        _anchorColumn = _caretColumn;
        _pendingCaretReveal = false;
        _firstVisibleLine = Clamp(DocToDisplay(Clamp(firstDocumentLine, 0, lastLine)), 0, MaxFirstLine());
        _horizontalOffset = 0;
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Places the caret, clears the selection, brings it into view and takes focus.</summary>
    public void MoveCaretTo(long line, int column)
    {
        if (_document == null)
        {
            return;
        }

        _caretLine = Clamp(line, 0, Math.Max(0, _document.LineCount - 1));
        _caretColumn = Math.Clamp(column, 0, _document.GetLineLength(_caretLine));
        _anchorLine = _caretLine;
        _anchorColumn = _caretColumn;
        EnsureCaretVisible();
        Focus();
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>Sets the selection from an anchor to a caret, brings the caret into view and focuses.</summary>
    public void SetSelection(long anchorLine, int anchorColumn, long caretLine, int caretColumn)
    {
        if (_document == null)
        {
            return;
        }

        _anchorLine = Clamp(anchorLine, 0, Math.Max(0, _document.LineCount - 1));
        _anchorColumn = Math.Clamp(anchorColumn, 0, _document.GetLineLength(_anchorLine));
        _caretLine = Clamp(caretLine, 0, Math.Max(0, _document.LineCount - 1));
        _caretColumn = Math.Clamp(caretColumn, 0, _document.GetLineLength(_caretLine));
        EnsureCaretVisible();
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>Selects whole lines from <paramref name="startLine"/> through <paramref name="endLine"/>.</summary>
    public void SelectLineRange(long startLine, long endLine)
    {
        if (_document == null)
        {
            return;
        }

        endLine = Clamp(endLine, 0, Math.Max(0, _document.LineCount - 1));
        SetSelection(startLine, 0, endLine, _document.GetLineLength(endLine));
    }

    /// <summary>The selected text, or null if it would exceed <paramref name="maxChars"/>.</summary>
    public string? GetSelectedText(int maxChars)
    {
        if (!HasSelection || _document == null)
        {
            return string.Empty;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        return _document.GetTextRange(sl, sc, el, ec, maxChars);
    }

    /// <summary>Maps a point in the control to the nearest (line, column).</summary>
    public (long Line, int Column) PositionFromPoint(Point point) => PointToPosition(point);

    /// <summary>The half-open range of the word the column sits in or beside; empty when there is no word.</summary>
    internal static (int Start, int End) WordBoundsAt(string line, int column)
    {
        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

        var start = Math.Clamp(column, 0, line.Length);
        var end = start;
        while (start > 0 && IsWord(line[start - 1]))
        {
            start--;
        }

        while (end < line.Length && IsWord(line[end]))
        {
            end++;
        }

        return (start, end);
    }

    /// <summary>Up/Down/PageUp/PageDown by <paramref name="lines"/> visible lines, keeping the column across short lines.</summary>
    private void MoveVertically(long lines, bool extend)
    {
        if (_document == null || _document.LineCount == 0)
        {
            return;
        }

        var cell = _stickyCell >= 0 ? _stickyCell : CaretCellInRow;
        var display = CaretRow + lines;
        var lastDisplay = Math.Max(0, VisibleLineCount - 1);
        if (display < 0)
        {
            MoveCaret((0L, 0), extend);   // past the top: start of the document
            return;
        }

        if (display > lastDisplay)
        {
            var last = _document.LineCount - 1;
            MoveCaret((last, _document.GetLineLength(last)), extend);   // past the bottom: end of the document
            return;
        }

        var line = DisplayToDoc(display);
        MoveCaret((line, ColumnInRow(View(line), RowWithinLine(display, line), cell)), extend);
        _stickyCell = cell;
    }

    /// <summary>Home: the first non-blank character, or column 0 when already there (or the line is all blank).</summary>
    private int SmartHomeColumn()
    {
        var text = CaretLineText;
        var indent = 0;
        while (indent < text.Length && (text[indent] == ' ' || text[indent] == '\t'))
        {
            indent++;
        }

        return _caretColumn == indent || indent == text.Length ? 0 : indent;
    }

    /// <summary>
    /// The bracket next to the caret (after it first, then before it) and its partner, or null. Counts nesting of the same
    /// bracket kind over at most <see cref="BRACKET_SCAN_LINES"/> lines; it does not know about strings or comments.
    /// </summary>
    private ((long Line, int Column) Open, (long Line, int Column) Close)? FindBracketPair()
    {
        if (_document == null || _document.LineCount == 0 || _document is not InMemoryDocument)
        {
            return null;
        }

        var text = CaretLineText;
        foreach (var column in new[] { _caretColumn, _caretColumn - 1 })
        {
            if (column < 0 || column >= text.Length)
            {
                continue;
            }

            var ch = text[column];
            var openIndex = "([{".IndexOf(ch);
            var closeIndex = ")]}".IndexOf(ch);
            if (openIndex >= 0 && ScanBracket(_caretLine, column, ch, ")]}"[openIndex], forward: true) is { } close)
            {
                return ((_caretLine, column), close);
            }

            if (closeIndex >= 0 && ScanBracket(_caretLine, column, ch, "([{"[closeIndex], forward: false) is { } open)
            {
                return (open, (_caretLine, column));
            }
        }

        return null;
    }

    private (long Line, int Column)? ScanBracket(long line, int column, char self, char partner, bool forward)
    {
        var depth = 0;
        var step = forward ? 1 : -1;
        for (var scanned = 0; scanned < BRACKET_SCAN_LINES && line >= 0 && line < _document!.LineCount; scanned++)
        {
            var text = _document.GetLine(line);
            var start = scanned == 0 ? column : forward ? 0 : text.Length - 1;
            for (var i = start; i >= 0 && i < text.Length; i += step)
            {
                if (text[i] == self)
                {
                    depth++;
                }
                else if (text[i] == partner && --depth == 0)
                {
                    return (line, i);
                }
            }

            line += step;
        }

        return null;
    }

    /// <summary>Scrolls the view by whole lines without moving the caret (Ctrl+Up/Down).</summary>
    private void ScrollLines(long lines)
    {
        _firstVisibleLine = Clamp(_firstVisibleLine + lines, 0, MaxFirstLine());
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Selects the whole document.</summary>
    public void SelectAll()
    {
        if (_document == null || _document.LineCount == 0)
        {
            return;
        }

        _anchorLine = 0;
        _anchorColumn = 0;
        _caretLine = _document.LineCount - 1;
        _caretColumn = _document.GetLineLength(_caretLine);
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>True when <paramref name="column"/> falls between the halves of a surrogate pair (an emoji, say).</summary>
    private static bool SplitsSurrogatePair(string text, int column) =>
        column > 0 && column < text.Length && char.IsSurrogatePair(text[column - 1], text[column]);

    /// <summary>The column one character left of <paramref name="column"/>; a surrogate pair is one character. -1 at the start.</summary>
    private static int ColumnBefore(string text, int column) =>
        SplitsSurrogatePair(text, column - 1) ? column - 2 : column - 1;

    /// <summary>The column one character right of <paramref name="column"/>; a surrogate pair is one character. Past the end at the end.</summary>
    private static int ColumnAfter(string text, int column) =>
        SplitsSurrogatePair(text, column + 1) ? column + 2 : column + 1;

    /// <summary><paramref name="column"/>, or the start of the surrogate pair it would split.</summary>
    private static int SnapOffSurrogatePair(string text, int column) =>
        SplitsSurrogatePair(text, column) ? column - 1 : column;

    private (long Line, int Column) WordLeft()
    {
        if (_caretColumn == 0)
        {
            return (_caretLine, _caretColumn - 1);   // will roll to previous line end
        }

        var text = _document!.GetLine(_caretLine);
        var i = Math.Min(_caretColumn, text.Length) - 1;
        while (i > 0 && char.IsWhiteSpace(text[i - 1]))
        {
            i--;
        }

        while (i > 0 && !char.IsWhiteSpace(text[i - 1]))
        {
            i--;
        }

        return (_caretLine, i);
    }

    private (long Line, int Column) WordRight()
    {
        var text = _document!.GetLine(_caretLine);
        if (_caretColumn >= text.Length)
        {
            return (_caretLine, _caretColumn + 1);   // will roll to next line start
        }

        var i = _caretColumn;
        while (i < text.Length && !char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        return (_caretLine, i);
    }

    /// <param name="wrapLine">
    /// True for Left/Right, which roll onto the neighbouring line past an end. Vertical motion must not roll: a column past
    /// a shorter target line would skip that line, so it is clamped to the line's end instead.
    /// </param>
    private void MoveCaret((long Line, int Column) target, bool extend, bool wrapLine = false)
    {
        if (_document == null)
        {
            return;
        }

        var (line, column) = target;

        if (wrapLine && column < 0)
        {
            if (line > 0)
            {
                line -= 1;
                column = _document.GetLineLength(line);
            }
            else
            {
                column = 0;
            }
        }
        else if (wrapLine && line >= 0 && line < _document.LineCount && column > _document.GetLineLength(line))
        {
            if (line + 1 < _document.LineCount)
            {
                line += 1;
                column = 0;
            }
            else
            {
                column = _document.GetLineLength(line);
            }
        }

        line = Clamp(line, 0, Math.Max(0, _document.LineCount - 1));
        if (IsHidden(line))
        {
            line = SkipHidden(line, forward: line >= _caretLine);   // never land the caret on a collapsed line
        }

        _caretLine = line;
        _caretColumn = Math.Clamp(column, 0, _document.GetLineLength(_caretLine));
        _stickyCell = -1;   // MoveVertically sets it again after this call

        if (!extend)
        {
            _anchorLine = _caretLine;
            _anchorColumn = _caretColumn;
        }

        EnsureCaretVisible();
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void SetCaret(long line, int column)
    {
        _caretLine = _anchorLine = line;
        _caretColumn = _anchorColumn = column;
    }

    private bool SelectionSpansLines()
    {
        if (_document == null || !HasSelection)
        {
            return false;
        }

        var (startLine, _, endLine, _) = NormalisedSelection();
        return endLine > startLine;
    }

    private (long StartLine, int StartCol, long EndLine, int EndCol) NormalisedSelection()
    {
        if (_anchorLine < _caretLine || (_anchorLine == _caretLine && _anchorColumn <= _caretColumn))
        {
            return (_anchorLine, _anchorColumn, _caretLine, _caretColumn);
        }

        return (_caretLine, _caretColumn, _anchorLine, _anchorColumn);
    }

    private void EnsureCaretVisible()
    {
        // Before the first layout the viewport is empty: defer to the first Render (see _pendingCaretReveal).
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            _pendingCaretReveal = true;
            return;
        }

        ScrollCaretIntoView();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves the offsets so the caret is on screen, without telling anyone (see <see cref="Render"/>).</summary>
    private void ScrollCaretIntoView()
    {
        var caretDisplay = CaretRow;
        if (caretDisplay < _firstVisibleLine)
        {
            _firstVisibleLine = caretDisplay;
        }
        else if (!HasStyledLines)
        {
            if (caretDisplay >= _firstVisibleLine + ViewportLines)
            {
                _firstVisibleLine = Math.Max(0, caretDisplay - ViewportLines + 1);
            }
        }
        else if (TopOfDisplay(caretDisplay) is not { } top || top + RowHeightOfDoc(_caretLine) > Bounds.Height)
        {
            // Rows differ in height: walk up from the caret's row while the rows above still fit.
            var first = caretDisplay;
            var used = RowHeightOfDoc(_caretLine);
            while (first > 0)
            {
                var above = RowHeightOfDoc(DisplayToDoc(first - 1));
                if (used + above > Bounds.Height)
                {
                    break;
                }

                used += above;
                first--;
            }

            _firstVisibleLine = first;
        }

        if (IsWrapping)
        {
            _horizontalOffset = 0;   // wrapped text never scrolls sideways
            return;
        }

        var caretX = CellOf(CaretView, _caretColumn) * _charWidth;
        var viewWidth = Math.Max(0, Bounds.Width - _gutterWidth - TEXT_PADDING * 2);
        if (caretX - _horizontalOffset < 0)
        {
            _horizontalOffset = caretX;
        }
        else if (caretX - _horizontalOffset > viewWidth)
        {
            _horizontalOffset = caretX - viewWidth;
        }
    }

    private (long Line, int Column) PointToPosition(Point point)
    {
        if (_document == null || _document.LineCount == 0)
        {
            return (0, 0);
        }

        var display = Clamp(DisplayAtY(point.Y), 0, Math.Max(0, VisibleLineCount - 1));
        var line = DisplayToDoc(display);
        line = Clamp(line, 0, _document.LineCount - 1);
        var rawCell = Math.Max(0, (point.X - _gutterWidth - TEXT_PADDING + _horizontalOffset) / _charWidth);
        return (line, ColumnInRow(View(line), RowWithinLine(display, line), rawCell));
    }

    private long MaxFirstLine() => Math.Max(0, VisibleLineCount - 1);
}
