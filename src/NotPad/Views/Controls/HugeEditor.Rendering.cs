using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Styling;
using Avalonia.Threading;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    private static readonly IImmutableSolidColorBrush _linkBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x4F, 0xC1, 0xFF));
    private readonly Dictionary<uint, IImmutableSolidColorBrush> _syntaxBrushes = [];
    private static readonly IImmutableSolidColorBrush _searchHighlightBrush = new ImmutableSolidColorBrush(Color.FromArgb(0x66, 0xF2, 0xC0, 0x4D));
    private IBrush? _currentLineBrush;
    private ThemeVariant? _currentLineTheme;

    public override void Render(DrawingContext context)
    {
        var background = this.ResolveBrush("EditorBackgroundBrush", Color.FromRgb(0x1e, 0x1e, 0x1e));
        var foreground = this.ResolveBrush("EditorForegroundBrush", Colors.Gainsboro);
        var lineNumberBrush = this.ResolveBrush("LineNumberBrush", Color.FromRgb(0x80, 0x80, 0x80));
        var selectionBrush = this.ResolveBrush("EditorSelectionBrush", Color.FromArgb(0x66, 0x3a, 0x6e, 0xa5));
        var gutterBackground = this.ResolveBrush("PanelBackgroundBrush", Color.FromRgb(0x25, 0x25, 0x25));
        var markBrush = this.ResolveBrush("FaintForegroundBrush", Color.FromRgb(0x5C, 0x62, 0x70));
        IBrush[]? functionTextBrushes = null;
        var glyphs = IsFunctionColumnVisible && _document is InMemoryDocument { FunctionCount: > 0 }
            ? FunctionGlyphs(gutterBackground)
            : null;

        context.FillRectangle(background, new Rect(Bounds.Size));
        context.FillRectangle(gutterBackground, new Rect(0, 0, _gutterWidth, Bounds.Height));
        var placeholderPen = DrawFunctionColumnChrome(context, markBrush);

        if (_document == null || _document.LineCount == 0)
        {
            DrawCaretIfEmpty(context, foreground);
            return;
        }

        // A caret reveal deferred until the control had a size. The offsets move now so this frame draws the caret's
        // lines, but ViewChanged is posted: its listeners change properties, and invalidating inside the render pass throws.
        if (_pendingCaretReveal && Bounds.Width > 0 && Bounds.Height > 0)
        {
            _pendingCaretReveal = false;
            ScrollCaretIntoView();
            Dispatcher.UIThread.Post(() => ViewChanged?.Invoke(this, EventArgs.Empty));
        }

        var textLeft = _gutterWidth + TEXT_PADDING - _horizontalOffset;
        var visible = ViewportLines + 1;
        var (selStartLine, selStartCol, selEndLine, selEndCol) = NormalisedSelection();
        var hasSelection = selStartLine != selEndLine || selStartCol != selEndCol;
        var bracketPair = hasSelection ? null : FindBracketPair();
        var bracketPen = bracketPair == null ? null : new Pen(lineNumberBrush, 1);

        // The first visible line is a display index; map it to a document line, then walk visible lines
        // (skipping collapsed regions) as we draw down the viewport.
        var firstDoc = DisplayToDoc(_firstVisibleLine);

        // Tokenise the visible lines once, so each is drawn with syntax colours from the cache below.
        var lastVisible = Math.Min(firstDoc + visible, _document.LineCount - 1);
        _highlighter?.EnsureRange(firstDoc, lastVisible, _document.GetLine);

        // Squiggles: in-memory notes only, never a huge file, and only once the dictionary is ready.
        var spellOn = _spell is { IsReady: true } && _document is InMemoryDocument;

        var docLine = firstDoc;
        var subStart = RowWithinLine(_firstVisibleLine, firstDoc);
        var rowTop = 0.0;
        while (rowTop < Bounds.Height)
        {
            var lineIndex = docLine;
            if (lineIndex >= _document.LineCount)
            {
                break;
            }

            var view = View(lineIndex);
            var styled = view.Format != null ? LayoutOf(view) : null;
            var rowHeight = styled?.Height ?? _lineHeight;
            var rowStarts = RowStarts(view);
            for (var sub = Math.Min(subStart, rowStarts.Length - 1); sub < rowStarts.Length && rowTop < Bounds.Height; sub++, rowTop += rowHeight)
            {
                var y = rowTop + _textTop;
                var text = view.Text;
                var firstRowOfLine = sub == 0;

                // Gutter text sits on the line's baseline, which a bigger font on the line moves down.
                double GutterY(FormattedText gutterText) => styled == null ? y : rowTop + styled.BaselineY - gutterText.Baseline;

                // A wrapped row is the line's text viewed through a window: shifted left by the row's start, clipped at its end.
                var shiftX = IsWrapping ? CellOf(view, rowStarts[sub]) * _charWidth : 0;
                var rowRight = IsWrapping && sub + 1 < rowStarts.Length
                    ? textLeft + ((CellOf(view, rowStarts[sub + 1]) - CellOf(view, rowStarts[sub])) * _charWidth)
                    : Bounds.Width;
                var foldEnd = FoldEndAt(lineIndex);

                // The caret's line gets a faint band (not while selecting, where the selection says enough).
                if (NotPad.Services.EditorLook.HighlightCurrentLine && !hasSelection && lineIndex == _caretLine)
                {
                    context.FillRectangle(CurrentLineBrush(), new Rect(_gutterWidth, rowTop, Math.Max(0, Bounds.Width - _gutterWidth), rowHeight));
                }

                // Fold arrows: a right arrow on a collapsed region (click opens it), a down arrow on the first line of a
                // multi-line selection (click collapses it).
                if (_foldMarginWidth > 0 && firstRowOfLine)
                {
                    var arrow = foldEnd >= 0 ? FOLD_COLLAPSED_ARROW
                        : hasSelection && lineIndex == selStartLine && selEndLine > selStartLine ? FOLD_OPEN_ARROW
                        : null;
                    if (arrow != null)
                    {
                        var arrowText = new FormattedText(arrow, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, foldEnd >= 0 ? foreground : lineNumberBrush);
                        context.DrawText(arrowText, new Point((_foldMarginWidth - arrowText.Width) / 2, GutterY(arrowText)));
                    }
                }

                // A row's text is clipped to the text area: scrolled sideways, it must never paint over the gutter.
                var rowClipRect = IsWrapping
                    ? new Rect(textLeft, rowTop, Math.Max(0, rowRight - textLeft), rowHeight)
                    : new Rect(_gutterWidth, rowTop, Math.Max(0, Bounds.Width - _gutterWidth), rowHeight);
                DrawingContext.PushedState? rowClip = context.PushClip(rowClipRect);
                DrawingContext.PushedState? rowShift = IsWrapping ? context.PushTransform(Matrix.CreateTranslation(-shiftX, 0)) : null;
                if (hasSelection && lineIndex >= selStartLine && lineIndex <= selEndLine)
                {
                    var from = lineIndex == selStartLine ? selStartCol : 0;
                    var to = lineIndex == selEndLine ? selEndCol : text.Length;
                    var extendNewline = lineIndex < selEndLine ? 0.4 : 0.0;   // show the line break as selected
                    var x0 = textLeft + CellOf(view, from) * _charWidth;
                    var width = (CellOf(view, to) - CellOf(view, from) + extendNewline) * _charWidth;
                    context.FillRectangle(selectionBrush, new Rect(x0, rowTop, Math.Max(width, 1), rowHeight));
                }

                // The bracket at the caret and its partner get a thin box.
                if (bracketPair is { } pair)
                {
                    foreach (var (bracketLine, bracketColumn) in new[] { pair.Open, pair.Close })
                    {
                        if (bracketLine == lineIndex)
                        {
                            var bx = textLeft + CellOf(view, bracketColumn) * _charWidth;
                            var bw = (CellOf(view, bracketColumn + 1) - CellOf(view, bracketColumn)) * _charWidth;
                            context.DrawRectangle(null, bracketPen!, new Rect(bx + 0.5, rowTop + 0.5, Math.Max(1, bw - 1), rowHeight - 1));
                        }
                    }
                }

                // "Find all": highlight every match of the search pattern on this visible line.
                if (_highlight != null && text.Length > 0)
                {
                    DrawSearchHighlight(context, view, textLeft, rowTop, rowHeight);
                }

                rowShift?.Dispose();
                rowClip?.Dispose();

                if (_showLineNumbers && firstRowOfLine)
                {
                    var number = new FormattedText((lineIndex + 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, lineNumberBrush);
                    context.DrawText(number, new Point(_numbersWidth - GUTTER_GAP - number.Width, GutterY(number)));
                }

                if (placeholderPen != null && firstRowOfLine && _document is InMemoryDocument memory)
                {
                    DrawFunctionCell(context, memory, lineIndex, rowTop, rowHeight, selectionBrush, placeholderPen, glyphs);
                }

                rowClip = context.PushClip(rowClipRect);
                rowShift = IsWrapping ? context.PushTransform(Matrix.CreateTranslation(-shiftX, 0)) : null;
                if (text.Length > 0)
                {
                    // A line with a function carries that function's colour in its text, whether or not the column shows.
                    var lineBrush = foreground;
                    var lineFunction = _functionColumnEnabled && _document is InMemoryDocument functionDocument
                        ? functionDocument.GetFunction(lineIndex)
                        : LineFunction.None;
                    if (lineFunction != LineFunction.None)
                    {
                        functionTextBrushes ??= FunctionTextBrushes();
                        lineBrush = functionTextBrushes[(int)lineFunction];
                    }

                    var spans = TextSpans(lineIndex, text);
                    if (styled == null)
                    {
                        DrawPlainText(context, text, spans, lineBrush, lineFunction, textLeft, shiftX, y);
                    }
                    else
                    {
                        DrawStyledText(context, text, styled, spans, lineBrush, lineFunction, textLeft, shiftX, rowTop);
                    }

                    if (spellOn)
                    {
                        DrawSpellingErrors(context, view, textLeft, rowTop, rowHeight, styled?.BaselineY ?? (_textTop + _baseline));
                    }
                }

                // A collapsed region's header shows a marker and a count of the hidden lines.
                if (foldEnd >= 0)
                {
                    var marker = string.Create(CultureInfo.InvariantCulture, $"  ▸ {foldEnd - lineIndex:N0} lines");
                    var markerText = new FormattedText(marker, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, markBrush);
                    context.DrawText(markerText, new Point(textLeft + CellOf(view, text.Length) * _charWidth, GutterY(markerText)));
                }

                rowShift?.Dispose();
                rowClip?.Dispose();
            }

            subStart = 0;
            docLine = NextVisibleDoc(docLine);
        }

        using (context.PushClip(new Rect(_gutterWidth, 0, Math.Max(0, Bounds.Width - _gutterWidth), Bounds.Height)))
        {
            DrawCaret(context, foreground, textLeft);
        }
    }

    /// <summary>A colour (and maybe an underline) over part of a line, in document columns.</summary>
    private readonly record struct TextSpan(int Start, int Length, IBrush Brush, bool Underline);

    /// <summary>A line's colours and underlines: syntax first, then attachment and web links over it.</summary>
    private List<TextSpan> TextSpans(long lineIndex, string text)
    {
        var spans = new List<TextSpan>();
        if (_highlighter != null)
        {
            foreach (var run in _highlighter.Runs(lineIndex))
            {
                if (run.Start < text.Length)
                {
                    spans.Add(new TextSpan(run.Start, Math.Min(run.Length, text.Length - run.Start), SyntaxBrush(run.Color), false));
                }
            }
        }

        if (_isAttachmentName != null)
        {
            foreach (var (start, length, name) in AttachmentLink.Scan(text))
            {
                if (start < text.Length && _isAttachmentName(name))
                {
                    spans.Add(new TextSpan(start, Math.Min(length, text.Length - start), _linkBrush, true));
                }
            }
        }

        if (_openWebLink != null && text.Contains('.', StringComparison.Ordinal))
        {
            foreach (var (start, length, _) in WebLink.Scan(text))
            {
                spans.Add(new TextSpan(start, length, _linkBrush, true));
            }
        }

        return spans;
    }

    /// <summary>Draws a line without fonts in the editor font, cut to the cells on screen when it is very long.</summary>
    private void DrawPlainText(
        DrawingContext context, string text, List<TextSpan> spans, IBrush lineBrush, LineFunction lineFunction, double textLeft, double shiftX, double y)
    {
        var drawn = ExpandTabs(text);
        var tabbed = !ReferenceEquals(drawn, text);

        // The drawn string is in cells (tabs expanded), so the window is too.
        var (windowStart, windowEnd) = VisibleCellWindow(drawn.Length, textLeft, shiftX);
        var shown = windowStart == 0 && windowEnd == drawn.Length ? drawn : drawn[windowStart..windowEnd];
        var formatted = new FormattedText(shown, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, lineBrush);
        if (lineFunction == LineFunction.Done)
        {
            formatted.SetTextDecorations(TextDecorations.Strikethrough);
        }

        foreach (var (start, length, brush, underline) in spans)
        {
            var spanStart = tabbed ? PlainCellOf(text, start) : start;
            var spanEnd = tabbed ? PlainCellOf(text, start + length) : start + length;
            var from = Math.Max(spanStart, windowStart) - windowStart;
            var to = Math.Min(spanEnd, windowEnd) - windowStart;
            if (to <= from)
            {
                continue;
            }

            formatted.SetForegroundBrush(brush, from, to - from);
            if (underline)
            {
                formatted.SetTextDecorations(TextDecorations.Underline, from, to - from);
            }
        }

        context.DrawText(formatted, new Point(textLeft + (windowStart * _charWidth), y));
    }

    /// <summary>Draws a line with fonts piece by piece, each in its font, all on the line's baseline.</summary>
    private void DrawStyledText(
        DrawingContext context,
        string text,
        StyledLayout styled,
        List<TextSpan> spans,
        IBrush lineBrush,
        LineFunction lineFunction,
        double textLeft,
        double shiftX,
        double rowTop)
    {
        foreach (var segment in styled.Segments)
        {
            if (textLeft + segment.X > Bounds.Width + shiftX)
            {
                break;
            }

            var piece = new FormattedText(
                text.Substring(segment.Start, segment.End - segment.Start),
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                segment.Typeface,
                segment.Size,
                lineBrush);
            if (lineFunction == LineFunction.Done)
            {
                piece.SetTextDecorations(TextDecorations.Strikethrough);
            }

            foreach (var (start, length, brush, underline) in spans)
            {
                var from = Math.Max(start, segment.Start);
                var to = Math.Min(start + length, segment.End);
                if (to > from)
                {
                    piece.SetForegroundBrush(brush, from - segment.Start, to - from);
                    if (underline)
                    {
                        piece.SetTextDecorations(TextDecorations.Underline, from - segment.Start, to - from);
                    }
                }
            }

            context.DrawText(piece, new Point(textLeft + segment.X, rowTop + styled.BaselineY - piece.Baseline));
        }
    }

    private void DrawSearchHighlight(DrawingContext context, LineView view, double textLeft, double y, double rowHeight)
    {
        try
        {
            foreach (var hit in _highlight!.Matches(view.Text))
            {
                var hx = textLeft + CellOf(view, hit.Column) * _charWidth;
                var hw = (CellOf(view, hit.Column + hit.Length) - CellOf(view, hit.Column)) * _charWidth;
                context.FillRectangle(_searchHighlightBrush, new Rect(hx, y, hw, rowHeight));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Drop the pattern so the next frame doesn't pay the timeout again; find next/previous still work.
            _highlight = null;
            Log?.Warn("HugeEditor - highlight stopped - Reason=timeout");
        }
    }

    private IImmutableSolidColorBrush SyntaxBrush(Color color)
    {
        var key = color.ToUInt32();
        if (!_syntaxBrushes.TryGetValue(key, out var brush))
        {
            brush = new ImmutableSolidColorBrush(color);
            _syntaxBrushes[key] = brush;
        }

        return brush;
    }

    private void DrawCaret(DrawingContext context, IBrush brush, double textLeft)
    {
        if (!IsFocused || !_caretOn)
        {
            return;
        }

        if (TopOfDisplay(CaretRow) is not { } y)
        {
            return;
        }

        var x = textLeft + CaretCellInRow * _charWidth;
        context.DrawLine(new Pen(brush, 1.5), new Point(x, y + 1), new Point(x, y + RowHeightOfDoc(_caretLine) - 1));
    }

    private void DrawCaretIfEmpty(DrawingContext context, IBrush brush)
    {
        if (IsFocused && _caretOn)
        {
            var x = _gutterWidth + TEXT_PADDING;
            context.DrawLine(new Pen(brush, 1.5), new Point(x, 1), new Point(x, _lineHeight - 1));
        }
    }

    /// <summary>The current-line band: the theme's <c>EditorCurrentLineBrush</c>, else a faint tint.</summary>
    private IBrush CurrentLineBrush()
    {
        if (_currentLineBrush != null && _currentLineTheme == ActualThemeVariant)
        {
            return _currentLineBrush;
        }

        _currentLineTheme = ActualThemeVariant;
        _currentLineBrush = this.TryFindResource("EditorCurrentLineBrush", ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : new SolidColorBrush(ActualThemeVariant == ThemeVariant.Dark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0D, 0x00, 0x00, 0x00));
        return _currentLineBrush;
    }
}
