using Avalonia;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    /// <summary>The narrow margin left of the line numbers holding the fold arrows.</summary>
    private double _foldMarginWidth;

    private const string FOLD_COLLAPSED_ARROW = "▸";
    private const string FOLD_OPEN_ARROW = "▾";
    private const double FOLD_MARGIN_EM = 1.1;

    /// <summary>Collapsed regions: each hides document lines (Header, Last]; the header stays visible. Sorted, non-overlapping.</summary>
    private readonly List<(long Header, long Last)> _folds = [];

    /// <summary>The document's line count when the folds were last right; an edit shifts them by the difference.</summary>
    private long _foldLineCount;

    /// <summary>
    /// Set by the editor's own edits until <see cref="AfterMutation"/> shifts the folds, so the note's Changed they raise
    /// is not taken for a change made elsewhere (see <see cref="SyncFoldsAfterOutsideChange"/>).
    /// </summary>
    private bool _editingDocument;

    /// <summary>Total number of visible lines (document lines minus the collapsed ones).</summary>
    private long VisibleLineCount => IsWrapping ? RowPrefix()[^1] : (_document?.LineCount ?? 0) - TotalHidden();

    private long TotalHidden()
    {
        long hidden = 0;
        foreach (var (header, last) in _folds)
        {
            hidden += last - header;
        }

        return hidden;
    }

    private long HiddenBefore(long docLine)
    {
        long hidden = 0;
        foreach (var (header, last) in _folds)
        {
            if (header >= docLine)
            {
                break;
            }

            hidden += Math.Min(last, docLine - 1) - header;
        }

        return hidden;
    }

    private bool IsHidden(long docLine)
    {
        foreach (var (header, last) in _folds)
        {
            if (docLine > header && docLine <= last)
            {
                return true;
            }

            if (header >= docLine)
            {
                break;
            }
        }

        return false;
    }

    /// <summary>If a fold starts on <paramref name="docLine"/>, the last hidden line; otherwise -1.</summary>
    private long FoldEndAt(long docLine)
    {
        foreach (var (header, last) in _folds)
        {
            if (header == docLine)
            {
                return last;
            }

            if (header > docLine)
            {
                break;
            }
        }

        return -1;
    }

    private long NextVisibleDoc(long docLine)
    {
        var end = FoldEndAt(docLine);
        return end >= 0 ? end + 1 : docLine + 1;
    }

    private long PrevVisibleDoc(long docLine)
    {
        var line = docLine - 1;
        while (line >= 0 && IsHidden(line))
        {
            line--;
        }

        return Math.Max(0, line);
    }

    private long SkipHidden(long docLine, bool forward)
    {
        if (!IsHidden(docLine))
        {
            return docLine;
        }

        if (forward)
        {
            foreach (var (header, last) in _folds)
            {
                if (docLine > header && docLine <= last)
                {
                    return Math.Min(last + 1, Math.Max(0, (_document?.LineCount ?? 1) - 1));
                }
            }

            return docLine;
        }

        return PrevVisibleDoc(docLine);
    }

    /// <summary>Collapses the lines the selection touches under their first line.</summary>
    public void CollapseSelection()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        AddFold(start, end);
    }

    /// <summary>Expands the fold on (or containing) the caret line.</summary>
    public void ExpandAtCaret()
    {
        for (var i = 0; i < _folds.Count; i++)
        {
            if (_caretLine >= _folds[i].Header && _caretLine <= _folds[i].Last)
            {
                _folds.RemoveAt(i);
                AfterFoldsChanged();
                return;
            }
        }
    }

    /// <summary>Expands every collapsed region.</summary>
    public void UnfoldAll()
    {
        if (_folds.Count > 0)
        {
            _folds.Clear();
            AfterFoldsChanged();
        }
    }

    private void AddFold(long header, long last)
    {
        if (last <= header || _document == null)
        {
            return;   // need at least one line to hide
        }

        // Drop any existing folds that overlap the new range, then insert in order.
        _folds.RemoveAll(f => !(f.Last < header || f.Header > last));
        var index = _folds.FindIndex(f => f.Header > header);
        if (index < 0)
        {
            _folds.Add((header, last));
        }
        else
        {
            _folds.Insert(index, (header, last));
        }

        // The caret must not sit on a now-hidden line.
        if (IsHidden(_caretLine))
        {
            _caretLine = _anchorLine = header;
            _caretColumn = _anchorColumn = 0;
        }

        AfterFoldsChanged();
    }

    /// <summary>True when the caret line is a collapsed region's first line or inside one.</summary>
    public bool HasFoldAtCaret => _folds.Exists(fold => _caretLine >= fold.Header && _caretLine <= fold.Last);

    /// <summary>True when any region is collapsed.</summary>
    public bool HasFolds => _folds.Count > 0;

    /// <summary>True when the selection covers more than one line, so it can be collapsed.</summary>
    public bool CanCollapseSelection => _document != null && SelectedLineRange.StartLine < SelectedLineRange.EndLine;

    /// <summary>
    /// Moves the folds after an edit. The caret ends an edit at the end of what was inserted (or where text was deleted), so the
    /// changed lines are the <c>delta</c> lines just above it (inserted) or the ones that followed it (deleted). Folds wholly before
    /// the change stay, folds wholly after move by the difference, and a fold the change touched is opened.
    /// </summary>
    private void ShiftFoldsAfterEdit()
    {
        _rowPrefix = null;
        var count = _document?.LineCount ?? 0;
        var delta = count - _foldLineCount;
        _foldLineCount = count;
        if (_folds.Count == 0 || delta == 0)
        {
            return;
        }

        // In the old numbering, the edit replaced lines [from, to].
        var from = delta > 0 ? _caretLine - delta : _caretLine;
        var to = delta > 0 ? _caretLine - delta : _caretLine - delta;
        for (var i = _folds.Count - 1; i >= 0; i--)
        {
            var (header, last) = _folds[i];
            if (last < from)
            {
                continue;
            }

            if (header > to)
            {
                _folds[i] = (header + delta, last + delta);
                continue;
            }

            _folds.RemoveAt(i);
        }

        _folds.RemoveAll(fold => fold.Header < 0 || fold.Last >= count || fold.Last <= fold.Header);
    }

    /// <summary>
    /// After a change the editor did not make line by line (the Todos panel, an undo) the folds cannot know which lines
    /// moved: when the line count changed they open, as for a line command, and the count is taken afresh.
    /// </summary>
    private void SyncFoldsAfterOutsideChange()
    {
        var count = _document?.LineCount ?? 0;
        if (_editingDocument || count == _foldLineCount)
        {
            return;
        }

        _folds.Clear();
        _foldLineCount = count;
    }

    /// <summary>A click in the fold margin: opens a collapsed region, or collapses the selection from its first line.</summary>
    private bool OnFoldMarginPressed(Point point)
    {
        if (_document == null || _document.LineCount == 0)
        {
            return false;
        }

        var display = Clamp(DisplayAtY(point.Y), 0, Math.Max(0, VisibleLineCount - 1));
        var line = DisplayToDoc(display);
        if (ExpandFoldAt(line))
        {
            return true;
        }

        var (start, end) = SelectedLineRange;
        if (HasSelection && end > start && line == start)
        {
            CollapseSelection();
            return true;
        }

        return false;
    }

    /// <summary>Opens the region whose first line is <paramref name="header"/>; false when there is none.</summary>
    private bool ExpandFoldAt(long header)
    {
        var index = _folds.FindIndex(fold => fold.Header == header);
        if (index < 0)
        {
            return false;
        }

        _folds.RemoveAt(index);
        AfterFoldsChanged();
        return true;
    }

    private void AfterFoldsChanged()
    {
        _rowPrefix = null;
        _foldLineCount = _document?.LineCount ?? 0;
        _firstVisibleLine = Clamp(_firstVisibleLine, 0, MaxFirstLine());
        EnsureCaretVisible();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }
}
