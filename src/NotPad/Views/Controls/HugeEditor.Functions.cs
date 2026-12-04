using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    /// <summary>The function column's width, in ems of the editor font, so it scales with zoom.</summary>
    private const double FUNCTION_COLUMN_WIDTH_EM = 1.6;

    private const double FUNCTION_STRIP_WIDTH = 8;
    private const double FUNCTION_EDGE_WIDTH = 4;
    private const double PLACEHOLDER_RADIUS_SCALE = 0.14;
    private const string FUNCTION_EDGE_TIP = "Collapse the function column (Ctrl+Shift+E)";
    private const string FUNCTION_STRIP_TIP = "Show the function column (Ctrl+Shift+E)";

    /// <summary>A function glyph's size as a share of the smaller of the row height and the column width.</summary>
    private const double FUNCTION_GLYPH_SCALE = 0.55;

    /// <summary>A glyph's outline is its size divided by this (at least one pixel); so is the In for review dot's radius.</summary>
    private const double GLYPH_STROKE_DIVISOR = 8;

    /// <summary>The Done check's stroke and the Comment bars' height are the glyph size divided by this.</summary>
    private const double CHECK_STROKE_DIVISOR = 7;

    /// <summary>The Done check's thinnest stroke, so it stays readable at small sizes.</summary>
    private const double MIN_CHECK_STROKE = 1.2;

    /// <summary>The Comment bars sit this share of the glyph size above and below its centre.</summary>
    private const double COMMENT_BAR_OFFSET = 0.25;

    /// <summary>The lower Comment bar's length as a share of the glyph size.</summary>
    private const double COMMENT_SHORT_BAR = 0.65;

    private const string TODO_TIP_TICK = " — click to mark done, right-click for more";
    private const string TODO_TIP_UNTICK = " — click to mark not done, right-click for more";

    /// <summary>The status shown when a function changes while the column that shows it is hidden.</summary>
    internal const string FUNCTION_COLUMN_HIDDEN_MESSAGE = "Function column hidden — Ctrl+Shift+E to show";

    /// <summary>The Done check's three points (left, bottom, right), as shares of the glyph box from its top-left corner.</summary>
    private static readonly (double X, double Y)[] _checkPoints = [(0.22, 0.52), (0.42, 0.72), (0.78, 0.30)];

    /// <summary>Whether this tab can carry line functions at all (notes, not huge or streamed files).</summary>
    private bool _functionColumnEnabled;

    /// <summary>The user's View &gt; Function Column choice; hiding draws nothing and keeps the functions.</summary>
    private bool _showFunctionColumn = true;

    /// <summary>The tooltip the column last set on this control, so moving off the column clears only its own.</summary>
    private string? _functionTip;

    private double _functionColumnWidth;

    /// <summary>The thin strip drawn in place of a collapsed function column, so it is always there to click open.</summary>
    private double _functionStripWidth;

    /// <summary>A drag down the function column: the line it started on, or -1 when none is in progress.</summary>
    private long _functionDragStart = -1;

    private long _functionDragEnd = -1;
    private Point _functionPressPoint;

    /// <summary>The function glyphs' brushes, pens and diamond for the current theme and glyph size; null to rebuild.</summary>
    private FunctionGlyphCache? _glyphCache;

    /// <summary>Raised on a click in the function column, with the lines the menu should act on; the host opens the menu.</summary>
    public event EventHandler<FunctionMenuRequestEventArgs>? FunctionMenuRequested;

    /// <summary>The column's collapse edge or the collapsed strip was clicked: the host flips View > Function Column.</summary>
    public event EventHandler? FunctionColumnToggleRequested;

    /// <summary>
    /// Raised when a verb or an undo changed line functions while the column that shows them is hidden, so the host can
    /// say why nothing visible happened.
    /// </summary>
    public event EventHandler? HiddenFunctionsChanged;

    /// <summary>The user's choice to show the function column (View &gt; Function Column). Hidden keeps every function.</summary>
    public bool ShowFunctionColumn
    {
        get => _showFunctionColumn;
        set
        {
            if (_showFunctionColumn == value)
            {
                return;
            }

            _showFunctionColumn = value;
            RecomputeGutter();
            InvalidateVisual();
        }
    }

    /// <summary>True when the function column is drawn: the tab supports functions, the user shows it, and a note is open.</summary>
    internal bool IsFunctionColumnVisible => _functionColumnEnabled && _showFunctionColumn && _document is InMemoryDocument;

    /// <summary>True when the column is hidden but this note supports functions, so the thin strip is drawn instead.</summary>
    internal bool IsFunctionColumnCollapsed => _functionColumnEnabled && !_showFunctionColumn && _document is InMemoryDocument;

    /// <summary>Where the function column starts, in control coordinates, for tests.</summary>
    internal double FunctionColumnLeft => _numbersWidth;

    /// <summary>Where the function column ends, in control coordinates, for tests.</summary>
    internal double FunctionColumnRight => _numbersWidth + _functionColumnWidth;

    /// <summary>The function column's tooltip text right now, for tests.</summary>
    internal string? FunctionTip => _functionTip;

    /// <summary>
    /// Whether this tab carries line functions: the column, the function verbs, Enter's function continuation and the
    /// Copy with Functions paste. False for huge and streamed files, which have none.
    /// </summary>
    public void SetFunctionColumn(bool enabled)
    {
        if (_functionColumnEnabled == enabled)
        {
            return;
        }

        _functionColumnEnabled = enabled;
        RecomputeGutter();
        InvalidateVisual();
    }

    /// <summary>
    /// The functions of the lines a function verb acts on (see <see cref="SetLineFunctions"/>), for menu check marks.
    /// Empty when the tab has no functions.
    /// </summary>
    public IReadOnlyList<LineFunction> FunctionTargetFunctions()
    {
        if (!TryGetFunctionTargets(out var memory, out var start, out var end, out var skipBlank))
        {
            return [];
        }

        List<LineFunction> functions = [];
        for (var line = start; line <= end; line++)
        {
            if (!skipBlank || !string.IsNullOrWhiteSpace(memory.GetLine(line)))
            {
                functions.Add(memory.GetFunction(line));
            }
        }

        return functions;
    }

    /// <summary>
    /// Sets <paramref name="function"/> on the selected lines (or the caret line) as one undo step, keeping the selection.
    /// False, with no step, when nothing changes or the tab has no functions.
    /// </summary>
    /// <remarks>
    /// In a range of several lines, blank lines keep what they have when a function is set (a gap between items is not a
    /// todo), unless every line is blank; None clears every line. A selection ending at column 0 of a line leaves that line out.
    /// </remarks>
    public bool SetLineFunctions(LineFunction function)
    {
        if (!TryGetFunctionTargets(out var memory, out var start, out var end, out var skipBlank))
        {
            return false;
        }

        var functions = new LineFunction[end - start + 1];
        for (var line = start; line <= end; line++)
        {
            var keep = function != LineFunction.None && skipBlank && string.IsNullOrWhiteSpace(memory.GetLine(line));
            functions[line - start] = keep ? memory.GetFunction(line) : function;
        }

        if (!memory.SetFunctions(start, functions))
        {
            return false;
        }

        AfterFunctionChange();
        return true;
    }

    /// <summary>Ctrl+Enter, the quick tick: open lines go to Done, Done to None, others to To do (<see cref="LineFunctions.NextInCycle"/>), one undo step.</summary>
    public bool CycleLineFunctions() =>
        _functionColumnEnabled && SetLineFunctions(LineFunctions.NextInCycle(FunctionTargetFunctions()));

    /// <summary>
    /// Edit &gt; Convert Typed Checkboxes to Functions over the whole note (<see cref="TypedCheckboxConversion"/>), as one
    /// undo step. Returns how many lines were converted; 0 makes no step.
    /// </summary>
    public int ConvertTypedCheckboxes()
    {
        if (!_functionColumnEnabled || _document is not InMemoryDocument memory)
        {
            return 0;
        }

        var result = TypedCheckboxConversion.Convert(memory.Lines, memory.Functions);
        if (result == null)
        {
            return 0;
        }

        memory.ReplaceLines(result.FirstLine, result.Lines.Count, result.Lines, result.Functions);
        AfterStructuralEdit(_anchorLine, _anchorColumn, _caretLine, _caretColumn);
        ReportIfFunctionsHidden();
        return result.Converted;
    }

    /// <summary>
    /// The lines a function verb acts on (the selected lines, or the caret line), and whether blank lines among them are
    /// skipped when a function is set: only in a range of several lines that has some text.
    /// </summary>
    private bool TryGetFunctionTargets(out InMemoryDocument memory, out int start, out int end, out bool skipBlank)
    {
        memory = null!;
        start = end = 0;
        skipBlank = false;
        if (!_functionColumnEnabled || _document is not InMemoryDocument document || document.LineCount == 0)
        {
            return false;
        }

        memory = document;
        var (startLine, endLine) = SelectedLineRange;
        start = (int)Clamp(startLine, 0, document.LineCount - 1);
        end = (int)Clamp(endLine, start, document.LineCount - 1);
        for (var line = start; end > start && line <= end && !skipBlank; line++)
        {
            skipBlank = !string.IsNullOrWhiteSpace(document.GetLine(line));
        }

        return true;
    }

    /// <summary>Repaints and reports a change to line functions alone: the text, caret and folds are untouched.</summary>
    private void AfterFunctionChange()
    {
        RestartCaret();
        Edited?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        ReportIfFunctionsHidden();
    }

    /// <summary>Raises <see cref="HiddenFunctionsChanged"/> when the tab has functions but the user has hidden the column.</summary>
    private void ReportIfFunctionsHidden()
    {
        if (_functionColumnEnabled && !_showFunctionColumn && _document is InMemoryDocument)
        {
            HiddenFunctionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// One line's cell in the function column: the drag highlight, then its glyph, or a faint hollow dot where a function
    /// would go so every line shows the column is there.
    /// </summary>
    private void DrawFunctionCell(
        DrawingContext context,
        InMemoryDocument memory,
        long lineIndex,
        double rowTop,
        double rowHeight,
        IBrush selectionBrush,
        Pen placeholderPen,
        FunctionGlyphCache? glyphs)
    {
        var function = memory.GetFunction(lineIndex);
        if (_functionDragStart >= 0 && _functionDragEnd >= 0
            && lineIndex >= Math.Min(_functionDragStart, _functionDragEnd) && lineIndex <= Math.Max(_functionDragStart, _functionDragEnd))
        {
            context.FillRectangle(selectionBrush, new Rect(_numbersWidth, rowTop, _functionColumnWidth, rowHeight));
        }

        if (function == LineFunction.None || glyphs == null)
        {
            var radius = Math.Max(1.5, _functionColumnWidth * PLACEHOLDER_RADIUS_SCALE);
            context.DrawEllipse(null, placeholderPen, new Point(_numbersWidth + _functionColumnWidth / 2, rowTop + rowHeight / 2), radius, radius);
        }
        else
        {
            DrawFunctionGlyph(context, function, rowTop + ((rowHeight - _lineHeight) / 2), glyphs);
        }
    }

    /// <summary>
    /// Draws what shows the function column is there: its border lines (the right one is the collapse edge) when shown,
    /// or the thin strip with a chevron when collapsed. Returns the pen for the per-line placeholder dots, or null when the
    /// column is not drawn.
    /// </summary>
    private Pen? DrawFunctionColumnChrome(DrawingContext context, IBrush markBrush)
    {
        if (IsFunctionColumnCollapsed)
        {
            var strip = new Rect(_numbersWidth, 0, _functionStripWidth, Bounds.Height);
            context.FillRectangle(new SolidColorBrush(Colors.Gray, 0.18), strip);
            context.DrawLine(new Pen(markBrush, 1), new Point(strip.Right - 0.5, 0), new Point(strip.Right - 0.5, Bounds.Height));
            var chevron = new FormattedText("›", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, markBrush);
            context.DrawText(chevron, new Point(strip.X + (strip.Width - chevron.Width) / 2, 2));
            return null;
        }

        if (!IsFunctionColumnVisible)
        {
            return null;
        }

        var pen = new Pen(markBrush, 1);
        var left = _numbersWidth + 0.5;
        var right = _numbersWidth + _functionColumnWidth - 0.5;
        context.FillRectangle(new SolidColorBrush(Colors.Gray, 0.08), new Rect(_numbersWidth, 0, _functionColumnWidth, Bounds.Height));
        if (_numbersWidth > 0)
        {
            context.DrawLine(pen, new Point(left, 0), new Point(left, Bounds.Height));
        }

        context.DrawLine(pen, new Point(right, 0), new Point(right, Bounds.Height));
        return pen;
    }

    /// <summary>True over the collapsed strip, or over the shown column's right edge (its collapse handle).</summary>
    private bool IsOverFunctionToggle(Point point) =>
        (IsFunctionColumnCollapsed && point.X >= _numbersWidth && point.X < _numbersWidth + _functionStripWidth)
        || (IsFunctionColumnVisible && point.X >= _numbersWidth + _functionColumnWidth - FUNCTION_EDGE_WIDTH && point.X < _numbersWidth + _functionColumnWidth);

    /// <summary>The line under <paramref name="point"/> for a column drag, clamped to the document.</summary>
    private long FunctionDragLineAt(Point point)
    {
        if (_document == null || _document.LineCount == 0)
        {
            return -1;
        }

        var display = Math.Clamp(DisplayAtY(point.Y), 0, Math.Max(0, VisibleLineCount - 1));
        return DisplayToDoc(display);
    }

    /// <summary>
    /// The cached brushes, pens and diamond for the function glyphs, rebuilt when the theme or the glyph size changes.
    /// The brushes are the theme's, with the Dark theme's values as fallbacks.
    /// </summary>
    /// <summary>Each function's colour, index = function value; used for the glyphs and the line's text.</summary>
    private IBrush[] FunctionTextBrushes()
    {
        var brushes = new IBrush[(int)LineFunction.Note + 1];
        brushes[(int)LineFunction.ToDo] = ResolveBrush("FunctionToDoBrush", Color.FromRgb(0x5E, 0xA0, 0xFF));
        brushes[(int)LineFunction.InProgress] = ResolveBrush("FunctionInProgressBrush", Color.FromRgb(0xE2, 0xB9, 0x3B));
        brushes[(int)LineFunction.InReview] = ResolveBrush("FunctionInReviewBrush", Color.FromRgb(0xC5, 0x86, 0xC0));
        brushes[(int)LineFunction.Done] = ResolveBrush("FunctionDoneBrush", Color.FromRgb(0x4E, 0xC2, 0x7A));
        brushes[(int)LineFunction.Comment] = ResolveBrush("FunctionCommentBrush", Color.FromRgb(0x8A, 0x90, 0x9C));
        brushes[(int)LineFunction.Note] = ResolveBrush("FunctionNoteBrush", Color.FromRgb(0xE8, 0x8B, 0x4A));
        return brushes;
    }

    private FunctionGlyphCache FunctionGlyphs(IBrush columnBackground)
    {
        var size = Math.Min(_lineHeight, _functionColumnWidth) * FUNCTION_GLYPH_SCALE;
        if (_glyphCache is { } cached && cached.Size == size)
        {
            return cached;
        }

        var brushes = FunctionTextBrushes();

        var stroke = Math.Max(1, size / GLYPH_STROKE_DIVISOR);
        var pens = new IPen[brushes.Length];
        for (var i = 1; i < brushes.Length; i++)
        {
            pens[i] = new Pen(brushes[i], stroke);
        }

        // The check is cut out in the column's own colour, so it reads as a hole in the filled square.
        var checkPen = new Pen(columnBackground, Math.Max(MIN_CHECK_STROKE, size / CHECK_STROKE_DIVISOR));

        // Built once around (0, 0) and drawn under a translation.
        var diamond = new StreamGeometry();
        using (var figure = diamond.Open())
        {
            figure.BeginFigure(new Point(0, -size / 2), isFilled: false);
            figure.LineTo(new Point(size / 2, 0));
            figure.LineTo(new Point(0, size / 2));
            figure.LineTo(new Point(-size / 2, 0));
            figure.EndFigure(isClosed: true);
        }

        _glyphCache = new FunctionGlyphCache(size, brushes, pens, checkPen, diamond);
        return _glyphCache;
    }

    /// <summary>
    /// One function's glyph, centred in the column on the row at <paramref name="y"/>. Vector shapes, not font glyphs, so
    /// they look the same with any font: To do a hollow square, In progress half filled, In for review a diamond with a
    /// dot, Done a filled square with a check cut out in the column's colour, Comment two short bars.
    /// </summary>
    private void DrawFunctionGlyph(DrawingContext context, LineFunction function, double y, FunctionGlyphCache glyphs)
    {
        if (function == LineFunction.None || (int)function >= glyphs.Brushes.Length)
        {
            return;
        }

        var brush = glyphs.Brushes[(int)function];
        var pen = glyphs.Pens[(int)function];
        var size = glyphs.Size;
        var centreX = _numbersWidth + _functionColumnWidth / 2;
        var centreY = y + _lineHeight / 2;
        var box = new Rect(centreX - size / 2, centreY - size / 2, size, size);

        switch (function)
        {
            case LineFunction.ToDo:
                context.DrawRectangle(null, pen, box);
                break;
            case LineFunction.InProgress:
                context.FillRectangle(brush, new Rect(box.X, box.Y, box.Width / 2, box.Height));
                context.DrawRectangle(null, pen, box);
                break;
            case LineFunction.InReview:
                using (context.PushTransform(Matrix.CreateTranslation(centreX, centreY)))
                {
                    context.DrawGeometry(null, pen, glyphs.Diamond);
                }

                var dot = size / GLYPH_STROKE_DIVISOR;
                context.DrawEllipse(brush, null, new Point(centreX, centreY), dot, dot);
                break;
            case LineFunction.Done:
                context.FillRectangle(brush, box);
                var (leftX, leftY) = _checkPoints[0];
                var (bottomX, bottomY) = _checkPoints[1];
                var (rightX, rightY) = _checkPoints[2];
                var bottom = new Point(box.X + size * bottomX, box.Y + size * bottomY);
                context.DrawLine(glyphs.CheckPen, new Point(box.X + size * leftX, box.Y + size * leftY), bottom);
                context.DrawLine(glyphs.CheckPen, bottom, new Point(box.X + size * rightX, box.Y + size * rightY));
                break;
            case LineFunction.Note:
                context.DrawEllipse(brush, null, new Point(centreX, centreY), size / 2, size / 2);
                break;
            case LineFunction.Comment:
                var barHeight = Math.Max(1, size / CHECK_STROKE_DIVISOR);
                context.FillRectangle(brush, new Rect(box.X, centreY - size * COMMENT_BAR_OFFSET, size, barHeight));
                context.FillRectangle(brush, new Rect(box.X, centreY + size * COMMENT_BAR_OFFSET - barHeight, size * COMMENT_SHORT_BAR, barHeight));
                break;
        }
    }

    /// <summary>The function glyphs' drawing resources for one theme and glyph size; pen index = function value.</summary>
    private sealed record FunctionGlyphCache(double Size, IBrush[] Brushes, IPen[] Pens, IPen CheckPen, Geometry Diamond);

    /// <summary>True when <paramref name="point"/> is inside the drawn function column.</summary>
    private bool IsOverFunctionColumn(Point point) =>
        IsFunctionColumnVisible && point.X >= _numbersWidth && point.X < _numbersWidth + _functionColumnWidth;

    /// <summary>The document line drawn at <paramref name="point"/>'s row, or -1 below the last line.</summary>
    private long DocumentLineAtRow(Point point)
    {
        if (_document == null || point.Y < 0)
        {
            return -1;
        }

        var display = DisplayAtY(point.Y);
        return display < VisibleLineCount ? DisplayToDoc(display) : -1;
    }

    /// <summary>
    /// A click in the function column: the menu targets the selected lines when the click is inside the selection, else
    /// the clicked line, where the caret goes. The host opens the menu; nothing here starts a selection.
    /// </summary>
    private void OnFunctionColumnPressed(Point point)
    {
        if (TargetFunctionRow(point) is { } target)
        {
            FunctionMenuRequested?.Invoke(this, new FunctionMenuRequestEventArgs(target.Start, target.End, point));
        }
    }

    /// <summary>
    /// A click on a todo's mark: ticks it Done, or a Done one back to To do, as one undo step. Inside a selection every todo
    /// line in it follows (all Done go back to To do, else all go Done); other lines keep their function. False when the
    /// clicked row is not a todo, so the caller opens the menu instead. Right-click still offers every function.
    /// </summary>
    private bool ToggleTodoAt(Point point)
    {
        var line = DocumentLineAtRow(point);
        if (line < 0 || _document is not InMemoryDocument memory || !LineFunctions.IsTodoState(memory.GetFunction(line)))
        {
            return false;
        }

        if (TargetFunctionRow(point) is not { } target)
        {
            return false;
        }

        var count = (int)(target.End - target.Start + 1);
        var functions = new LineFunction[count];
        var allDone = true;
        for (var i = 0; i < count; i++)
        {
            functions[i] = memory.GetFunction(target.Start + i);
            allDone &= !LineFunctions.IsTodoState(functions[i]) || functions[i] == LineFunction.Done;
        }

        for (var i = 0; i < count; i++)
        {
            if (LineFunctions.IsTodoState(functions[i]))
            {
                functions[i] = allDone ? LineFunction.ToDo : LineFunction.Done;
            }
        }

        if (memory.SetFunctions(target.Start, functions))
        {
            AfterFunctionChange();
        }

        return true;
    }

    /// <summary>
    /// Makes the row at <paramref name="point"/> the function verbs' target: the selected lines when the row is inside the
    /// selection, else that line, where the caret goes. Null below the last line, where there is nothing to set.
    /// </summary>
    private (long Start, long End)? TargetFunctionRow(Point point)
    {
        var line = DocumentLineAtRow(point);
        if (line < 0)
        {
            return null;
        }

        var (start, end) = SelectedLineRange;
        if (HasSelection && line >= start && line <= end)
        {
            return (start, end);
        }

        SetCaret(line, 0);
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        return (line, line);
    }

    /// <summary>The name of the function on the row under <paramref name="point"/>, or null when it has none.</summary>
    private string? FunctionTipAt(Point point)
    {
        var line = DocumentLineAtRow(point);
        if (line < 0 || _document is not InMemoryDocument memory)
        {
            return null;
        }

        var function = memory.GetFunction(line);
        return function switch
        {
            LineFunction.None => null,
            LineFunction.Done => LineFunctions.DisplayName(function) + TODO_TIP_UNTICK,
            _ when LineFunctions.IsTodoState(function) => LineFunctions.DisplayName(function) + TODO_TIP_TICK,
            _ => LineFunctions.DisplayName(function)
        };
    }

    /// <summary>Shows <paramref name="tip"/> as this control's tooltip, or clears a tip the column set; never another owner's.</summary>
    private void SetFunctionTip(string? tip)
    {
        if (string.Equals(tip, _functionTip, StringComparison.Ordinal))
        {
            return;
        }

        _functionTip = tip;
        ToolTip.SetTip(this, tip);
    }

    /// <summary>Enter at the end of a line that has a function (the caller checked the caret); false to fall back.</summary>
    /// <remarks>
    /// A blank line's function is cleared with no new line, which is how an empty item ends a run of todos. An open todo
    /// state carries on to the new line, which also gets the bullet when the line is a bullet item; an empty bullet item
    /// ends the list and drops the function, in one step. Done and Comment do not carry on. While the column is hidden
    /// none of this applies: Enter must not act on functions the user cannot see, so it is the plain or bullet break.
    /// </remarks>
    private bool TryContinueFunction()
    {
        if (!IsFunctionColumnVisible || _document is not InMemoryDocument memory)
        {
            return false;
        }

        var function = memory.GetFunction(_caretLine);
        if (function == LineFunction.None)
        {
            return false;
        }

        var text = memory.GetLine(_caretLine);
        if (string.IsNullOrWhiteSpace(text))
        {
            memory.SetFunctions(_caretLine, [LineFunction.None]);
            AfterFunctionChange();
            return true;
        }

        if (!LineFunctions.ContinuesOnEnter(function))
        {
            return false;
        }

        var continuation = ListEditing.Continue(text);
        if (continuation is { EndsList: true })
        {
            memory.ReplaceLines(_caretLine, 1, [string.Empty], [LineFunction.None]);
            SetCaret(_caretLine, 0);
            AfterMutation();
            return true;
        }

        var next = continuation is { } bullet ? bullet.InsertText.TrimStart('\n') : string.Empty;
        memory.ReplaceLines(_caretLine, 1, [text, next], [function, function]);
        SetCaret(_caretLine + 1, next.Length);
        AfterMutation();
        return true;
    }
}
