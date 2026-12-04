using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    /// <summary>
    /// Past this many cells a line is drawn only where it shows, plus <see cref="LONG_LINE_DRAW_MARGIN_CELLS"/> either side.
    /// Text layout is linear in the string it is given, every frame, so drawing a multi-megabyte line (minified JSON, one
    /// long log entry) whole froze the window on every repaint.
    /// </summary>
    private const int LONG_LINE_DRAW_CELLS = 4096;

    private const int LONG_LINE_DRAW_MARGIN_CELLS = 64;
    private const double GUTTER_GAP = 12;
    private Typeface _typeface = new(new FontFamily(NotPad.Services.EditorLook.DEFAULT_FONT));

    /// <summary>Space above the text inside a row, so taller line spacing keeps the text centred.</summary>
    private double _textTop;

    private double _baseline = 12;
    private double _fontSize = 13;
    private double _charWidth = 8;
    private double _lineHeight = 16;

    /// <summary>The editor font's text height (no line spacing), for lines with fonts of their own.</summary>
    private double _textHeight = 16;

    /// <summary>Bumped whenever the editor's own metrics change, which stales every cached line layout.</summary>
    private int _layoutVersion;

    /// <summary>The measured layout of each line that has fonts, keyed by its (immutable) format.</summary>
    private readonly ConditionalWeakTable<LineFormat, StyledLayout> _styledLayouts = [];

    private readonly Dictionary<string, Typeface> _typefaces = new(StringComparer.Ordinal);
    private readonly Dictionary<(Typeface Typeface, double Size), (double Baseline, double Height)> _fontMetrics = [];
    private double _gutterWidth = 48;
    private double _numbersWidth = 48;

    /// <summary>Segments longer than this are measured as evenly spaced, so a huge styled line never costs quadratic time.</summary>
    private const int MAX_MEASURED_SEGMENT = 4000;

    /// <summary>The gutter's full width (line numbers plus the function column), for tests.</summary>
    internal double GutterWidth => _gutterWidth;

    private void MeasureFont()
    {
        if (!string.Equals(_typeface.FontFamily.Name, NotPad.Services.EditorLook.FontFamily, StringComparison.Ordinal))
        {
            _typeface = new Typeface(new FontFamily(NotPad.Services.EditorLook.FontFamily));
            _glyphCache = null;
        }

        var probe = new FormattedText("0000000000", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, Brushes.White);
        _charWidth = probe.Width / 10.0;
        _lineHeight = Math.Ceiling(probe.Height * NotPad.Services.EditorLook.LineSpacing);
        _textTop = Math.Floor((_lineHeight - probe.Height) / 2);
        _baseline = probe.Baseline;
        _textHeight = probe.Height;
        _layoutVersion++;
        _fontMetrics.Clear();
        _rowPrefix = null;
    }

    /// <summary>Cells a tab character spans up to: the indent size, so tab-indented files line up like space-indented ones.</summary>
    private static int TabCells => NotPad.Services.EditorLook.IndentSize;

    /// <summary>A line's text with its fonts: what every horizontal measurement needs.</summary>
    private readonly record struct LineView(string Text, LineFormat? Format);

    /// <summary>One stretch of a line in a single font, drawn as one piece at <c>X</c> (pixels from the text's start).</summary>
    private readonly record struct StyledSegment(int Start, int End, Typeface Typeface, double Size, double X);

    /// <summary>
    /// A line with fonts, measured: the x of every column (pixels from the text's start), its pieces, the row height
    /// that fits its largest font, and where its baseline sits in the row.
    /// </summary>
    private sealed record StyledLayout(string Text, int Version, double[] X, StyledSegment[] Segments, double Height, double BaselineY);

    private LineView View(long line) => _document == null || _document.LineCount == 0
        ? new LineView(string.Empty, null)
        : new LineView(_document.GetLine(line), (_document as InMemoryDocument)?.GetFormat(line));

    private LineView CaretView => View(_caretLine);

    /// <summary>True when some line of the note has a font, so rows can differ in height.</summary>
    private bool HasStyledLines => _document is InMemoryDocument { HasFormats: true };

    /// <summary>The on-screen cell of <paramref name="column"/>: a fractional count of editor-font character widths.</summary>
    private double CellOf(LineView view, int column)
    {
        if (view.Format == null)
        {
            return PlainCellOf(view.Text, column);
        }

        var x = LayoutOf(view).X;
        var end = Math.Clamp(column, 0, view.Text.Length);
        return (x[end] / _charWidth) + (column - end);
    }

    /// <summary>The column nearest <paramref name="cell"/> (or at/left of it with <paramref name="floor"/>).</summary>
    private int ColumnAtCell(LineView view, double cell, bool floor = false)
    {
        if (view.Format == null)
        {
            return SnapOffSurrogatePair(view.Text, PlainColumnAtCell(view.Text, cell, floor));
        }

        var x = LayoutOf(view).X;
        var target = cell * _charWidth;
        var lo = 0;
        var hi = view.Text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (x[mid] <= target)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (floor || lo >= view.Text.Length)
        {
            return SnapOffSurrogatePair(view.Text, lo);
        }

        return SnapOffSurrogatePair(view.Text, target - x[lo] < x[lo + 1] - target ? lo : lo + 1);
    }

    /// <summary>The font's typeface and pixel size: an unset family is the editor's, sizes scale with the zoom.</summary>
    private (Typeface Typeface, double Size) Resolve(FontSpec font)
    {
        var typeface = _typeface;
        if (!string.IsNullOrEmpty(font.Family) && !_typefaces.TryGetValue(font.Family, out typeface))
        {
            typeface = new Typeface(new FontFamily(font.Family));
            _typefaces[font.Family] = typeface;
        }

        var size = font.Size is { } points ? points / AppConstants.DEFAULT_EDITOR_FONT_SIZE * _fontSize : _fontSize;
        return (typeface, size);
    }

    private (double Baseline, double Height) MetricsOf(Typeface typeface, double size)
    {
        if (!_fontMetrics.TryGetValue((typeface, size), out var metrics))
        {
            var probe = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, Brushes.White);
            metrics = (probe.Baseline, probe.Height);
            _fontMetrics[(typeface, size)] = metrics;
        }

        return metrics;
    }

    /// <summary>Measures a line with fonts (cached per format, text and editor metrics).</summary>
    private StyledLayout LayoutOf(LineView view)
    {
        var format = view.Format!;
        var text = view.Text;
        if (_styledLayouts.TryGetValue(format, out var cached) && cached.Version == _layoutVersion
            && (ReferenceEquals(cached.Text, text) || string.Equals(cached.Text, text, StringComparison.Ordinal)))
        {
            return cached;
        }

        var x = new double[text.Length + 1];
        var segments = new List<StyledSegment>();
        var ascent = _baseline;
        var descent = _textHeight - _baseline;

        // The line's own font sets the row even with no text on it, so an empty heading line is already tall.
        var (lineTypeface, lineSize) = Resolve(format.Line);
        var lineMetrics = MetricsOf(lineTypeface, lineSize);
        ascent = Math.Max(ascent, lineMetrics.Baseline);
        descent = Math.Max(descent, lineMetrics.Height - lineMetrics.Baseline);

        var at = 0.0;
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\t')
            {
                var stop = TabCells * _charWidth;
                at = (Math.Floor((at / stop) + 1e-9) + 1) * stop;
                x[++i] = at;
                continue;
            }

            var font = format.At(i);
            var end = i + 1;
            while (end < text.Length && text[end] != '\t' && format.At(end) == font)
            {
                end++;
            }

            var (typeface, size) = Resolve(font);
            using (var layout = new TextLayout(text.Substring(i, end - i), typeface, size, null))
            {
                var width = layout.WidthIncludingTrailingWhitespace;
                for (var k = i + 1; k < end; k++)
                {
                    x[k] = end - i > MAX_MEASURED_SEGMENT
                        ? at + (width * (k - i) / (end - i))
                        : at + layout.HitTestTextPosition(k - i).X;
                }

                x[end] = at + width;
            }

            var metrics = MetricsOf(typeface, size);
            ascent = Math.Max(ascent, metrics.Baseline);
            descent = Math.Max(descent, metrics.Height - metrics.Baseline);
            segments.Add(new StyledSegment(i, end, typeface, size, at));
            at = x[end];
            i = end;
        }

        var content = ascent + descent;
        var height = Math.Max(_lineHeight, Math.Ceiling(content * NotPad.Services.EditorLook.LineSpacing));
        var result = new StyledLayout(text, _layoutVersion, x, [.. segments], height, Math.Floor((height - content) / 2) + ascent);
        _styledLayouts.AddOrUpdate(format, result);
        return result;
    }

    /// <summary>The height of a document line's rows: the editor's, or taller for a line with a bigger font.</summary>
    private double RowHeightOfDoc(long docLine)
    {
        if (_document is InMemoryDocument { HasFormats: true } memory && memory.GetFormat(docLine) is { } format)
        {
            return LayoutOf(new LineView(memory.GetLine(docLine), format)).Height;
        }

        return _lineHeight;
    }

    /// <summary>The display row at <paramref name="y"/> (control coordinates); not clamped to the document.</summary>
    private long DisplayAtY(double y)
    {
        if (!HasStyledLines || y <= 0)
        {
            return _firstVisibleLine + (long)(y / _lineHeight);
        }

        var count = VisibleLineCount;
        var display = _firstVisibleLine;
        var top = 0.0;
        while (true)
        {
            var height = display < count ? RowHeightOfDoc(DisplayToDoc(display)) : _lineHeight;
            if (y < top + height)
            {
                return display;
            }

            top += height;
            display++;
        }
    }

    /// <summary>The top of display row <paramref name="display"/> in the view, or null when it is not on screen.</summary>
    private double? TopOfDisplay(long display)
    {
        if (display < _firstVisibleLine)
        {
            return null;
        }

        if (!HasStyledLines)
        {
            var plainTop = (display - _firstVisibleLine) * _lineHeight;
            return plainTop < Bounds.Height ? plainTop : null;
        }

        var top = 0.0;
        for (var row = _firstVisibleLine; row < display; row++)
        {
            top += RowHeightOfDoc(DisplayToDoc(row));
            if (top >= Bounds.Height)
            {
                return null;
            }
        }

        return top;
    }

    /// <summary>
    /// The cells of a plain line worth drawing: all of them for an ordinary line, and for a very long one only those
    /// between the gutter and the right edge (with a margin), given where the row is drawn and how far it is shifted.
    /// </summary>
    private (int Start, int End) VisibleCellWindow(int cells, double textLeft, double shiftX)
    {
        if (cells <= LONG_LINE_DRAW_CELLS || _charWidth <= 0)
        {
            return (0, cells);
        }

        var first = (int)Math.Floor((_gutterWidth - textLeft + shiftX) / _charWidth) - LONG_LINE_DRAW_MARGIN_CELLS;
        var last = (int)Math.Ceiling((Bounds.Width - textLeft + shiftX) / _charWidth) + LONG_LINE_DRAW_MARGIN_CELLS;
        var start = Math.Clamp(first, 0, cells);
        return (start, Math.Clamp(last, start, cells));
    }

    /// <summary>The on-screen cell of <paramref name="column"/> in plain <paramref name="text"/>: tabs advance to the next tab stop.</summary>
    private static int PlainCellOf(string text, int column)
    {
        var end = Math.Min(column, text.Length);
        if (text.IndexOf('\t', 0, end) < 0)
        {
            return column;
        }

        var cell = 0;
        for (var i = 0; i < end; i++)
        {
            cell = text[i] == '\t' ? cell + TabCells - (cell % TabCells) : cell + 1;
        }

        return cell + (column - end);
    }

    /// <summary>The column whose cell is nearest <paramref name="cell"/> (or at/left of it with <paramref name="floor"/>), plain text.</summary>
    private static int PlainColumnAtCell(string text, double cell, bool floor = false)
    {
        if (text.IndexOf('\t') < 0)
        {
            var plain = floor ? (int)Math.Floor(cell) : (int)Math.Round(cell);
            return Math.Clamp(plain, 0, text.Length);
        }

        var at = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var next = text[i] == '\t' ? at + TabCells - (at % TabCells) : at + 1;
            if (cell < next)
            {
                return floor || cell < (at + next) / 2.0 ? i : i + 1;
            }

            at = next;
        }

        return text.Length;
    }

    /// <summary>The line as drawn: tabs become spaces to their tab stop, so string index = cell.</summary>
    private static string ExpandTabs(string text)
    {
        if (text.IndexOf('\t') < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 16);
        foreach (var ch in text)
        {
            if (ch == '\t')
            {
                builder.Append(' ', TabCells - (builder.Length % TabCells));
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    /// <summary>The caret line's text, for cell maths; empty without a document.</summary>
    private string CaretLineText => _document == null || _document.LineCount == 0 ? string.Empty : _document.GetLine(_caretLine);

    private void OnEditorLookChanged(object? sender, EventArgs e)
    {
        MeasureFont();
        RecomputeGutter();
        EnsureCaretVisible();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The gutter is the line numbers, then the function column. The column lives inside <see cref="_gutterWidth"/>, so
    /// everything that measures from the gutter's edge (hit-testing, the caret, scrolling) stays right without knowing it.
    /// </summary>
    private void RecomputeGutter()
    {
        _rowPrefix = null;
        if (_showLineNumbers)
        {
            var digits = Math.Max(2, (_document?.LineCount ?? 0).ToString(CultureInfo.InvariantCulture).Length);
            _numbersWidth = digits * _charWidth + GUTTER_GAP * 2;
        }
        else
        {
            _numbersWidth = 0;
        }

        // The fold arrows sit in their own margin at the far left, inside the numbers' width.
        _foldMarginWidth = _document is InMemoryDocument ? Math.Ceiling(_fontSize * FOLD_MARGIN_EM) : 0;
        _numbersWidth += _foldMarginWidth;

        _functionColumnWidth = IsFunctionColumnVisible ? Math.Ceiling(_fontSize * FUNCTION_COLUMN_WIDTH_EM) : 0;
        _functionStripWidth = IsFunctionColumnCollapsed ? FUNCTION_STRIP_WIDTH : 0;
        var width = _numbersWidth + _functionColumnWidth + _functionStripWidth;
        _gutterWidth = width > 0 ? width : TEXT_PADDING;
    }
}
