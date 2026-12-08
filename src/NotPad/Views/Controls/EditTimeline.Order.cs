using System.Globalization;
using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;

namespace NotPad.Views.Controls;

/// <summary>
/// The timeline's order of the parts. The track stays in recorded time, so a part moved in the result stays where it
/// was recorded; once the order changes each part carries its number in the result. The selected part has a ⇄ handle
/// on it: dragged along the track it shows a see-through copy of the part under the pointer and a line where it will go,
/// and let go, raises <see cref="PartMoveRequested"/>.
/// </summary>
internal sealed partial class EditTimeline
{
    private const double GRIP_HEIGHT = 18;
    private const double GRIP_TOP_GAP = 3;
    private const double GRIP_PADDING = 6;
    private const double GRIP_MIN_PART_WIDTH = 30;
    private const double BADGE_SIZE = 16;
    private const double BADGE_INSET = 4;
    private const double DROP_LINE = 3;
    private const double DROP_OVERHANG = 4;
    private const double GHOST_MIN_WIDTH = 24;
    private const byte GHOST_ALPHA = 0x99;
    private const string GRIP_LABEL = "⇄ Move";
    private const string GRIP_SHORT_LABEL = "⇄";
    private const string PLAYS_FORMAT = "Plays {0}";

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> PartOrderProperty =
        AvaloniaProperty.Register<EditTimeline, IReadOnlyList<TimeRange>?>(nameof(PartOrder));

    private readonly Cursor _moveCursor = new(StandardCursorType.SizeAll);
    private TimeRange? _movingPart;
    private double _moveX;
    private bool _hoverOnGrip;

    /// <summary>A part was dragged by its handle and let go somewhere that changes the order. Raised before <see cref="SeekEnded"/>.</summary>
    public event EventHandler<PartMoveRequestedEventArgs>? PartMoveRequested;

    /// <summary>The parts in the order the result plays them; null or the same as <see cref="Segments"/> until one is moved.</summary>
    public IReadOnlyList<TimeRange>? PartOrder
    {
        get => GetValue(PartOrderProperty);
        set => SetValue(PartOrderProperty, value);
    }

    /// <summary>The part being dragged to another place, or null; for tests.</summary>
    internal TimeRange? MovingPart => _drag == DragKind.MovePart ? _movingPart : null;

    /// <summary>The centre of the selected part's move handle, or null when none shows; for tests.</summary>
    internal Point? MoveGripCentre => MoveGripRect() is { } grip ? grip.Rect.Center : null;

    /// <summary>The parts in the result's order: <see cref="PartOrder"/>, else the parts as recorded.</summary>
    private IReadOnlyList<TimeRange> OrderedParts() => PartOrder is { Count: > 0 } order ? order : Segments ?? [];

    /// <summary>True when the result plays the parts in another order than recorded.</summary>
    private bool IsReordered() => PartOrder is { Count: > 1 } order && Segments is { } segments && !order.SequenceEqual(segments);

    /// <summary>The selected part, when the selection is exactly one of several parts; else null.</summary>
    private TimeRange? SelectedPart()
    {
        var parts = OrderedParts();
        if (parts.Count < 2 || InMs is not { } inMs || OutMs is not { } outMs)
        {
            return null;
        }

        var selected = new TimeRange(inMs, outMs);
        return parts.Contains(selected) ? selected : null;
    }

    /// <summary>The selected part's move handle and its words, or null when there is none to show.</summary>
    private (Rect Rect, string Label, TimeRange Part)? MoveGripRect()
    {
        if (SelectedPart() is not { } part || DurationMs <= 0 || _drag == DragKind.MovePart || !InView((part.StartMs + part.EndMs) / 2d))
        {
            return null;
        }

        var left = XAt(part.StartMs, Bounds.Width);
        var right = XAt(part.EndMs, Bounds.Width);
        if (right - left < GRIP_MIN_PART_WIDTH)
        {
            return null;
        }

        var palette = _palette ??= new Palette(this);
        var text = GRIP_LABEL;
        var label = MakeText(text, palette.OnSpeedBand, FontWeight.SemiBold);
        if (label.Width + (2 * GRIP_PADDING) > right - left - 4)
        {
            text = GRIP_SHORT_LABEL;
            label = MakeText(text, palette.OnSpeedBand, FontWeight.SemiBold);
        }

        var width = label.Width + (2 * GRIP_PADDING);
        var rect = new Rect(((left + right) / 2) - (width / 2), TRACK_TOP + GRIP_TOP_GAP, width, GRIP_HEIGHT);
        return (rect, text, part);
    }

    /// <summary>The part whose move handle is under <paramref name="point"/>, or null.</summary>
    private TimeRange? MoveGripAt(Point point) =>
        MoveGripRect() is { } grip && grip.Rect.Inflate(2).Contains(point) ? grip.Part : null;

    private void StartMove(TimeRange part, double x, IPointer pointer)
    {
        _drag = DragKind.MovePart;
        _movingPart = part;
        _pressX = x;
        _moveX = x;
        _moved = false;
        pointer.Capture(this);
        SeekStarted?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>
    /// Where the part being moved can go: before each other part (at its left edge) and after the last (at its right
    /// edge), nearest the pointer first; each with the part it would play before (null: last) and its place then.
    /// </summary>
    private (double X, TimeRange? Before, int Place)? DropSlot()
    {
        if (_movingPart is not { } moving)
        {
            return null;
        }

        var others = OrderedParts().Where(part => part != moving).ToList();
        if (others.Count == 0)
        {
            return null;
        }

        (double X, TimeRange? Before, int Place)? best = null;
        for (var place = 0; place <= others.Count; place++)
        {
            var x = place < others.Count ? XAt(others[place].StartMs, Bounds.Width) : XAt(others[^1].EndMs, Bounds.Width);
            if (best is not { } found || Math.Abs(x - _moveX) < Math.Abs(found.X - _moveX))
            {
                best = (x, place < others.Count ? others[place] : null, place);
            }
        }

        return best;
    }

    /// <summary>The drag let go: asks for the move when the part would play somewhere new.</summary>
    private void FinishMove()
    {
        if (_movingPart is not { } moving || DropSlot() is not { } slot)
        {
            return;
        }

        var parts = OrderedParts();
        var from = -1;
        for (var index = 0; index < parts.Count; index++)
        {
            if (parts[index] == moving)
            {
                from = index;
            }
        }

        if (from >= 0 && slot.Place != from)
        {
            PartMoveRequested?.Invoke(this, new PartMoveRequestedEventArgs(moving, slot.Before));
        }
    }

    /// <summary>Each part's number in the result once the order has changed, and the selected part's move handle.</summary>
    private void DrawOrder(DrawingContext context, Palette palette, Rect trackRect, double width)
    {
        if (IsReordered() || _drag == DragKind.MovePart)
        {
            var parts = OrderedParts();
            for (var index = 0; index < parts.Count; index++)
            {
                var part = parts[index];
                var left = XAt(part.StartMs, width);
                var right = XAt(part.EndMs, width);
                if (right - left < BADGE_SIZE + (2 * BADGE_INSET) || !InView(part.StartMs) && !InView(part.EndMs))
                {
                    continue;
                }

                var badge = new Rect(left + BADGE_INSET, trackRect.Bottom - BADGE_SIZE - BADGE_INSET, BADGE_SIZE, BADGE_SIZE);
                context.DrawRectangle(palette.Accent, palette.HeadHaloPen, badge, BADGE_SIZE / 2, BADGE_SIZE / 2);
                var number = MakeText((index + 1).ToString(CultureInfo.CurrentCulture), palette.OnSpeedBand, FontWeight.Bold);
                context.DrawText(number, new Point(badge.Center.X - (number.Width / 2), badge.Center.Y - (number.Height / 2)));
            }
        }

        if (MoveGripRect() is { } grip)
        {
            var hot = _hoverOnGrip;
            context.DrawRectangle(hot ? palette.Foreground : palette.Accent, palette.HeadHaloPen, grip.Rect, GRIP_HEIGHT / 2, GRIP_HEIGHT / 2);
            var label = MakeText(grip.Label, hot ? palette.LabelBackground : palette.OnSpeedBand, FontWeight.SemiBold);
            context.DrawText(label, new Point(grip.Rect.Center.X - (label.Width / 2), grip.Rect.Center.Y - (label.Height / 2)));
        }
    }

    /// <summary>While a part is dragged: a see-through copy of it under the pointer and a line where it will go.</summary>
    private void DrawMoving(DrawingContext context, Palette palette, Rect trackRect, double width)
    {
        if (_drag != DragKind.MovePart || !_moved || _movingPart is not { } moving || DropSlot() is not { } slot)
        {
            return;
        }

        context.DrawLine(
            palette.DropPen,
            new Point(slot.X, trackRect.Top - DROP_OVERHANG),
            new Point(slot.X, trackRect.Bottom + DROP_OVERHANG));

        var partWidth = Math.Max(GHOST_MIN_WIDTH, XAt(moving.EndMs, width) - XAt(moving.StartMs, width));
        var ghost = new Rect(_moveX - (partWidth / 2), trackRect.Top, partWidth, trackRect.Height);
        context.DrawRectangle(WithAlpha(palette.Accent, GHOST_ALPHA), palette.SelectionPen, ghost, TRACK_CORNER, TRACK_CORNER);

        var label = MakeText(
            string.Format(CultureInfo.CurrentCulture, PLAYS_FORMAT, VideoEditorViewModel.Ordinal(slot.Place + 1)), palette.Foreground, FontWeight.SemiBold);
        var origin = new Point(
            Math.Clamp(_moveX - (label.Width / 2), LABEL_PADDING, Math.Max(LABEL_PADDING, width - label.Width - LABEL_PADDING)),
            (RULER_HEIGHT - label.Height) / 2);
        context.DrawRectangle(palette.LabelBackground, null, new Rect(origin, new Size(label.Width, label.Height)).Inflate(new Thickness(LABEL_PADDING, 0)), TRACK_CORNER, TRACK_CORNER);
        context.DrawText(label, origin);
    }
}
