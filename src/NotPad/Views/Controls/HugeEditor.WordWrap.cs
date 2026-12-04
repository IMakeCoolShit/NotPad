using NotPad.Core.LargeFiles;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    private static readonly int[] _singleRow = [0];
    private bool _wordWrap;
    private long[]? _rowPrefix;
    private int _rowPrefixCells = -1;

    /// <summary>Soft-wraps long lines at the window's width, breaking after spaces where it can. Notes only, not huge files.</summary>
    public bool WordWrap
    {
        get => _wordWrap;
        set
        {
            if (_wordWrap == value)
            {
                return;
            }

            var top = _document == null ? 0 : FirstVisibleDocumentLine;
            _wordWrap = value;
            _rowPrefix = null;
            _horizontalOffset = 0;
            _firstVisibleLine = _document == null ? 0 : Clamp(DocToDisplay(top), 0, MaxFirstLine());
            EnsureCaretVisible();
            InvalidateVisual();
            ViewChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool IsWrapping => _wordWrap && _document is InMemoryDocument;

    /// <summary>Cells one row holds: the text area's width. Before layout, effectively unlimited.</summary>
    private int WrapCells => Bounds.Width <= 0 || _charWidth <= 0
        ? int.MaxValue / 4
        : Math.Max(10, (int)Math.Floor((Bounds.Width - _gutterWidth - (TEXT_PADDING * 2)) / _charWidth));

    /// <summary>The column each row of <paramref name="view"/> starts at; one row when not wrapping or when it fits.</summary>
    private int[] RowStarts(LineView view)
    {
        var text = view.Text;
        var width = WrapCells;
        if (!IsWrapping || text.Length == 0 || (view.Format == null && text.Length <= width && text.IndexOf('\t') < 0))
        {
            return _singleRow;
        }

        var xs = view.Format == null ? null : LayoutOf(view).X;
        List<int> starts = [0];
        var rowStart = 0;
        var rowStartCell = 0.0;
        var cell = 0.0;
        var lastBreak = -1;
        for (var i = 0; i < text.Length; i++)
        {
            var next = xs != null ? xs[i + 1] / _charWidth
                : text[i] == '\t' ? cell + TabCells - (cell % TabCells) : cell + 1;
            if (next - rowStartCell > width && i > rowStart)
            {
                // Break after the last space in the row when there is one, else mid-word.
                var breakAt = lastBreak > rowStart ? lastBreak : i;
                starts.Add(breakAt);
                rowStart = breakAt;
                rowStartCell = CellOf(view, breakAt);
                lastBreak = -1;
            }

            if (text[i] is ' ' or '\t')
            {
                lastBreak = i + 1;
            }

            cell = next;
        }

        return [.. starts];
    }

    /// <summary>Row index where each document line starts (hidden lines take none); built on demand, dropped on any change.</summary>
    private long[] RowPrefix()
    {
        var count = _document?.LineCount ?? 0;
        var cells = WrapCells;
        if (_rowPrefix != null && _rowPrefixCells == cells && _rowPrefix.Length == count + 1)
        {
            return _rowPrefix;
        }

        var prefix = new long[count + 1];
        for (long i = 0; i < count; i++)
        {
            prefix[i + 1] = prefix[i] + (IsHidden(i) ? 0 : RowStarts(View(i)).Length);
        }

        _rowPrefix = prefix;
        _rowPrefixCells = cells;
        return prefix;
    }

    /// <summary>Which row of its line <paramref name="column"/> is on (0 when not wrapping).</summary>
    private int SubRowOf(LineView view, int column)
    {
        if (!IsWrapping)
        {
            return 0;
        }

        var starts = RowStarts(view);
        var row = 0;
        for (var i = 1; i < starts.Length && starts[i] <= column; i++)
        {
            row = i;
        }

        return row;
    }

    /// <summary>The first cell of row <paramref name="row"/> of <paramref name="view"/> (0 when not wrapping).</summary>
    private double RowShiftCells(LineView view, int row) =>
        IsWrapping && row > 0 ? CellOf(view, RowStarts(view)[Math.Min(row, RowStarts(view).Length - 1)]) : 0;

    /// <summary>The display row the caret is on.</summary>
    private long CaretRow => DocToDisplay(_caretLine) + SubRowOf(CaretView, _caretColumn);

    /// <summary>The caret's cell within its row.</summary>
    private double CaretCellInRow
    {
        get
        {
            var view = CaretView;
            return CellOf(view, _caretColumn) - RowShiftCells(view, SubRowOf(view, _caretColumn));
        }
    }

    /// <summary>The column at cell <paramref name="cell"/> of row <paramref name="row"/>, kept inside that row.</summary>
    private int ColumnInRow(LineView view, int row, double cell, bool floor = false)
    {
        if (!IsWrapping)
        {
            return ColumnAtCell(view, cell, floor);
        }

        var starts = RowStarts(view);
        row = Math.Clamp(row, 0, starts.Length - 1);
        var column = ColumnAtCell(view, cell + CellOf(view, starts[row]), floor);
        if (row + 1 < starts.Length)
        {
            column = Math.Min(column, Math.Max(starts[row], starts[row + 1] - 1));
        }

        return Math.Max(column, starts[row]);
    }

    /// <summary>The row of its line that display row <paramref name="display"/> is, for line <paramref name="docLine"/>.</summary>
    private int RowWithinLine(long display, long docLine) =>
        IsWrapping ? (int)Math.Max(0, display - DocToDisplay(docLine)) : 0;

    /// <summary>The document line shown at a given visible (display) index.</summary>
    private long DisplayToDoc(long display)
    {
        if (IsWrapping)
        {
            var prefix = RowPrefix();
            var lo = 0L;
            long hi = Math.Max(0, prefix.Length - 2);
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (prefix[mid] <= display)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return IsHidden(lo) ? PrevVisibleDoc(lo) : lo;
        }

        long doc = display;
        foreach (var (header, last) in _folds)
        {
            if (doc > header)
            {
                doc += last - header;
            }
        }

        return doc;
    }

    private long DocToDisplay(long docLine) => IsWrapping
        ? RowPrefix()[Clamp(docLine, 0, _document!.LineCount)]
        : docLine - HiddenBefore(docLine);
}
