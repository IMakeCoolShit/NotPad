using Avalonia;
using Avalonia.Input;
using NotPad.Core;

namespace NotPad.Views.Controls;

internal sealed partial class HugeEditor
{
    /// <summary>Pixels a press may move before its release counts as a drag rather than a click.</summary>
    private const double CLICK_SLOP = 4;

    private double _zoomAccumulator;
    private (long Line, int Start, int Length, string Name)? _pressedLink;
    private Point _linkPressPoint;
    private double _wheelRemainder;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_document != null && e.GetCurrentPoint(this).Properties.IsRightButtonPressed && IsOverFunctionColumn(e.GetPosition(this)))
        {
            // The context menu's Line Function then acts on the row that was right-clicked, not on the caret's line.
            TargetFunctionRow(e.GetPosition(this));
            return;
        }

        if (_document == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;   // only the left button moves the caret / starts a selection
        }

        Focus();
        if (_foldMarginWidth > 0 && e.GetPosition(this).X < _foldMarginWidth && OnFoldMarginPressed(e.GetPosition(this)))
        {
            e.Handled = true;
            return;
        }

        if (IsOverFunctionToggle(e.GetPosition(this)))
        {
            FunctionColumnToggleRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        if (IsOverFunctionColumn(e.GetPosition(this)))
        {
            if (e.ClickCount == 1)
            {
                // A press starts a possible drag; the release decides between one line's menu and the dragged range's.
                _functionPressPoint = e.GetPosition(this);
                _functionDragStart = FunctionDragLineAt(_functionPressPoint);
                _functionDragEnd = -1;
                e.Pointer.Capture(this);
            }

            e.Handled = true;   // never a text selection, and a double click does not select a word
            return;
        }

        var (line, column) = PointToPosition(e.GetPosition(this));

        // A click on a collapsed region's "▸ N lines" marker (anywhere past the header's text) opens it.
        if (e.ClickCount == 1 && FoldEndAt(line) >= 0
            && e.GetPosition(this).X > _gutterWidth + TEXT_PADDING - _horizontalOffset + ((CellOf(View(line), _document!.GetLineLength(line)) - RowShiftCells(View(line), RowStarts(View(line)).Length - 1)) * _charWidth)
            && ExpandFoldAt(line))
        {
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 1 && IsCtrlOnly(e.KeyModifiers) && WebLinkAt(line, column) is { } webUri)
        {
            _openWebLink!(webUri);
            e.Handled = true;
            return;
        }

        // Double-click selects the word under the pointer; triple-click selects the whole line.
        if (e.ClickCount == 2)
        {
            var text = _document.GetLine(line);
            var (wordStart, wordEnd) = WordBoundsAt(text, column);
            _anchorLine = line;
            _anchorColumn = wordStart;
            _caretLine = line;
            _caretColumn = wordEnd;
            _pressedLink = null;
            RestartCaret();
            CaretMoved?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
            return;
        }

        if (e.ClickCount >= 3)
        {
            _anchorLine = line;
            _anchorColumn = 0;
            _caretLine = line;
            _caretColumn = _document.GetLineLength(line);
            _pressedLink = null;
            RestartCaret();
            CaretMoved?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
            return;
        }

        // Remember a link pressed here; a plain click (no drag) that releases on it opens it. Shift+click extends a
        // selection, so it never opens one.
        var extend = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _pressedLink = extend ? null : LinkAtPoint(e.GetPosition(this));
        _linkPressPoint = e.GetPosition(this);

        _caretLine = line;
        _caretColumn = column;
        if (!extend)
        {
            _anchorLine = line;
            _anchorColumn = column;
        }

        _selecting = true;
        e.Pointer.Capture(this);
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_document == null)
        {
            return;
        }

        if (_functionDragStart >= 0)
        {
            var dragPoint = e.GetPosition(this);
            var dragLine = FunctionDragLineAt(dragPoint);
            if (dragLine >= 0 && (dragLine != _functionDragStart || _functionDragEnd >= 0))
            {
                _functionDragEnd = dragLine;
                if (dragPoint.Y < 0 || dragPoint.Y > Bounds.Height)
                {
                    // Past the edge: scroll so the drag can reach lines off screen.
                    _caretLine = dragLine;
                    _caretColumn = 0;
                    EnsureCaretVisible();
                }

                InvalidateVisual();
            }

            return;
        }

        if (!_selecting)
        {
            // Not dragging: show the hand over the function column and over a live link, so they read as clickable.
            var point = e.GetPosition(this);
            if (IsOverFunctionToggle(point))
            {
                Cursor = _handCursor;
                SetFunctionTip(IsFunctionColumnCollapsed ? FUNCTION_STRIP_TIP : FUNCTION_EDGE_TIP);
                return;
            }

            if (IsOverFunctionColumn(point))
            {
                Cursor = _handCursor;
                SetFunctionTip(FunctionTipAt(point));
                return;
            }

            SetFunctionTip(null);
            var (hoverLine, hoverColumn) = PointToPosition(point);
            var overLink = LinkAtPoint(point) != null
                || (IsCtrlOnly(e.KeyModifiers) && WebLinkAt(hoverLine, hoverColumn) != null);
            Cursor = overLink ? _handCursor : _ibeamCursor;
            return;
        }

        var (line, column) = PointToPosition(e.GetPosition(this));
        _caretLine = line;
        _caretColumn = column;
        EnsureCaretVisible();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _selecting = false;   // capture stolen mid-drag: stop tracking so the caret doesn't chase the cursor
        if (_functionDragStart >= 0)
        {
            _functionDragStart = -1;
            _functionDragEnd = -1;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _selecting = false;

        if (_functionDragStart >= 0)
        {
            var start = _functionDragStart;
            var end = _functionDragEnd;
            _functionDragStart = -1;
            _functionDragEnd = -1;
            e.Pointer.Capture(null);
            if (end < 0 || end == start)
            {
                // A plain click: a todo's mark ticks it; any other line gets the one-line (or selection) menu.
                if (!ToggleTodoAt(_functionPressPoint))
                {
                    OnFunctionColumnPressed(_functionPressPoint);
                }
            }
            else
            {
                // A drag: select the dragged lines whole, then open the menu, whose choice applies to all of them.
                var first = Math.Min(start, end);
                var last = Math.Max(start, end);
                _anchorLine = first;
                _anchorColumn = 0;
                _caretLine = last;
                _caretColumn = _document?.GetLineLength(last) ?? 0;
                RestartCaret();
                CaretMoved?.Invoke(this, EventArgs.Empty);
                FunctionMenuRequested?.Invoke(this, new FunctionMenuRequestEventArgs(first, last, e.GetPosition(this)));
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        e.Pointer.Capture(null);

        var pressed = _pressedLink;
        _pressedLink = null;
        if (pressed == null || _document == null || _openAttachment == null)
        {
            return;
        }

        // A drag that began on a link is a text selection, not a click.
        var delta = e.GetPosition(this) - _linkPressPoint;
        if (Math.Abs(delta.X) > CLICK_SLOP || Math.Abs(delta.Y) > CLICK_SLOP)
        {
            return;
        }

        if (LinkAtPoint(e.GetPosition(this)) is not { } link || link.Line != pressed.Value.Line || link.Start != pressed.Value.Start)
        {
            return;
        }

        var (name, positionMs) = AttachmentLink.ParseLink(link.Name);
        _openAttachment(name, positionMs);
        e.Handled = true;
    }

    private static bool IsCtrlOnly(KeyModifiers modifiers) =>
        modifiers.HasFlag(KeyModifiers.Control) && !modifiers.HasFlag(KeyModifiers.Alt) && !modifiers.HasFlag(KeyModifiers.Shift);

    /// <summary>The web address at a (line, column) as an openable URI, or null.</summary>
    private Uri? WebLinkAt(long line, int column)
    {
        if (_document == null || _openWebLink == null || line < 0 || line >= _document.LineCount)
        {
            return null;
        }

        var url = WebLink.At(_document.GetLine(line), column);
        return url == null ? null : WebLink.ToUri(url);
    }

    /// <summary>The live attachment link whose text is under <paramref name="point"/>, or null.</summary>
    /// <remarks>
    /// The character actually under the pointer, not the nearest caret position: space below the last line or past
    /// the end of a row would otherwise snap onto a link there and make the whole area open it.
    /// </remarks>
    private (long Line, int Start, int Length, string Name)? LinkAtPoint(Point point)
    {
        if (_document == null || _document.LineCount == 0 || point.Y < 0)
        {
            return null;
        }

        var display = DisplayAtY(point.Y);
        if (display < 0 || display >= VisibleLineCount)
        {
            return null;
        }

        var line = DisplayToDoc(display);
        var view = View(line);
        var row = RowWithinLine(display, line);
        var rawCell = (point.X - _gutterWidth - TEXT_PADDING + _horizontalOffset) / _charWidth;
        if (rawCell < 0)
        {
            return null;
        }

        var column = ColumnInRow(view, row, rawCell, floor: true);
        var rowStartCell = IsWrapping ? CellOf(view, RowStarts(view)[Math.Clamp(row, 0, RowStarts(view).Length - 1)]) : 0;
        if (column >= view.Text.Length || rawCell + rowStartCell >= CellOf(view, column + 1))
        {
            return null;   // past the end of the row's text
        }

        return LinkAt(line, column);
    }

    /// <summary>The live attachment link at a (line, column), or null.</summary>
    private (long Line, int Start, int Length, string Name)? LinkAt(long line, int column)
    {
        if (_document == null || _isAttachmentName == null || line < 0 || line >= _document.LineCount)
        {
            return null;
        }

        var text = _document.GetLine(line);
        foreach (var (start, length, name) in AttachmentLink.Scan(text))
        {
            if (column >= start && column < start + length && _isAttachmentName(name))
            {
                return (line, start, length, name);
            }
        }

        return null;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            RaiseZoomSteps(e.Delta.Y);
            e.Handled = true;   // Ctrl+wheel zooms; it never scrolls
            return;
        }

        if (_document == null)
        {
            return;
        }

        var horizontal = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? e.Delta.Y : e.Delta.X;
        if (horizontal != 0 && !IsWrapping)
        {
            _horizontalOffset = Math.Max(0, _horizontalOffset - horizontal * _charWidth * 3);
        }

        if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Delta.Y != 0)
        {
            // A touchpad sends small fractional steps: keep the remainder so slow scrolling still moves.
            _wheelRemainder += e.Delta.Y * 3;
            var lines = (long)Math.Truncate(_wheelRemainder);
            _wheelRemainder -= lines;
            if (lines != 0)
            {
                _firstVisibleLine = Clamp(_firstVisibleLine - lines, 0, MaxFirstLine());
                ViewChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        e.Handled = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Turns wheel deltas into whole zoom steps. A mouse notch is 1.0; a precision touchpad sends fractions, which
    /// add up until they make a notch. Reversing direction drops the partial amount, so the first notch back counts.
    /// </summary>
    private void RaiseZoomSteps(double deltaY)
    {
        if (deltaY == 0)
        {
            return;
        }

        if (Math.Sign(deltaY) != Math.Sign(_zoomAccumulator))
        {
            _zoomAccumulator = 0;
        }

        _zoomAccumulator += deltaY;
        while (Math.Abs(_zoomAccumulator) >= AppConstants.WHEEL_ZOOM_NOTCH)
        {
            var step = Math.Sign(_zoomAccumulator);
            _zoomAccumulator -= step * AppConstants.WHEEL_ZOOM_NOTCH;
            ZoomRequested?.Invoke(this, step);
        }
    }
}
