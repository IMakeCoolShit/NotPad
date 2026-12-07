using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels;

namespace NotPad.Views.Controls;

/// <summary>
/// The editor's sound lane: the recording's waveform on the timeline's own scale, so a sound lines up with the moment
/// above it. Kept parts are drawn in the accent colour and cut parts faded over a shaded band, as on the timeline; the
/// selection and the playhead run through it. With no waveform it says why (<see cref="StatusText"/>) instead.
/// </summary>
/// <remarks>
/// <para>
/// Every x comes from <see cref="EditTimeline.XAtMs(double, double, double, double)"/> over the same
/// <see cref="Viewport"/> as the timeline, so the lane must be laid out as wide as the timeline; zooming or scrolling
/// either moves both. The waveform is one geometry per colour, rebuilt only when the size, the peaks, the kept parts or
/// the part shown change; a playhead move redraws without rebuilding it. A quiet recording is scaled up to fill the
/// lane, as its shape is what is read here.
/// </para>
/// <para>
/// It seeks as the timeline's track does: a press or drag moves the playhead, between <see cref="SeekStarted"/> and
/// <see cref="SeekEnded"/>; Shift-drag selects; a double-click selects the kept part under it. Trimming stays on the
/// timeline's handles.
/// </para>
/// </remarks>
internal sealed class WaveformLane : Control
{
    private const double LANE_CORNER = 4;
    private const double LANE_INSET = 3;
    private const double PLAYHEAD_THICKNESS = 2;
    private const double MARK_THICKNESS = 1;
    private const double STATUS_FONT_SIZE = 11;
    private const double DRAG_THRESHOLD = 3;
    private const double CUT_HATCH_OPACITY = 0.6;

    /// <summary>Below this, the loudest sample is not scaled up: near-silence stays flat instead of becoming noise.</summary>
    private const float MIN_NORMALISE_LEVEL = 0.02f;

    private const string TRACK_BRUSH_KEY = "TileMediaBackgroundBrush";
    private const string FAINT_BRUSH_KEY = "FaintForegroundBrush";
    private const string MUTED_BRUSH_KEY = "MutedForegroundBrush";
    private const string ACCENT_BRUSH_KEY = "AccentForegroundBrush";
    private const string FOREGROUND_BRUSH_KEY = "ForegroundBrush";
    private const string SELECTION_BRUSH_KEY = "AccentGlowBrush";

    public static readonly StyledProperty<AudioPeaks?> PeaksProperty =
        AvaloniaProperty.Register<WaveformLane, AudioPeaks?>(nameof(Peaks));

    public static readonly StyledProperty<double> DurationMsProperty =
        AvaloniaProperty.Register<WaveformLane, double>(nameof(DurationMs));

    public static readonly StyledProperty<double> PositionMsProperty =
        AvaloniaProperty.Register<WaveformLane, double>(nameof(PositionMs), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<long?> InMsProperty =
        AvaloniaProperty.Register<WaveformLane, long?>(nameof(InMs), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<long?> OutMsProperty =
        AvaloniaProperty.Register<WaveformLane, long?>(nameof(OutMs), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> KeptRangesProperty =
        AvaloniaProperty.Register<WaveformLane, IReadOnlyList<TimeRange>?>(nameof(KeptRanges));

    public static readonly StyledProperty<string?> StatusTextProperty =
        AvaloniaProperty.Register<WaveformLane, string?>(nameof(StatusText));

    public static readonly StyledProperty<TimelineViewport?> ViewportProperty =
        AvaloniaProperty.Register<WaveformLane, TimelineViewport?>(nameof(Viewport));

    private readonly Cursor _seekCursor = new(StandardCursorType.Hand);

    private Palette? _palette;
    private (Geometry Kept, Geometry Cut)? _waveform;
    private (string Text, FormattedText Formatted)? _status;
    private bool _dragging;
    private bool _selecting;
    private bool _moved;
    private double _pressX;
    private long _selectAnchorMs;
    private double? _hoverX;

    static WaveformLane()
    {
        AffectsRender<WaveformLane>(PeaksProperty, DurationMsProperty, PositionMsProperty, InMsProperty, OutMsProperty, KeptRangesProperty, StatusTextProperty);
    }

    /// <remarks>The cursor is made here, not in the static constructor, which can run before the platform exists.</remarks>
    public WaveformLane()
    {
        Cursor = _seekCursor;
        ActualThemeVariantChanged += (_, _) =>
        {
            _palette = null;
            _status = null;
            InvalidateVisual();
        };
    }

    /// <summary>A press on the lane: the playhead is about to follow the pointer.</summary>
    public event EventHandler? SeekStarted;

    /// <summary>The pointer was let go (or lost); the playhead has settled.</summary>
    public event EventHandler? SeekEnded;

    public AudioPeaks? Peaks
    {
        get => GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public double DurationMs
    {
        get => GetValue(DurationMsProperty);
        set => SetValue(DurationMsProperty, value);
    }

    public double PositionMs
    {
        get => GetValue(PositionMsProperty);
        set => SetValue(PositionMsProperty, value);
    }

    public long? InMs
    {
        get => GetValue(InMsProperty);
        set => SetValue(InMsProperty, value);
    }

    public long? OutMs
    {
        get => GetValue(OutMsProperty);
        set => SetValue(OutMsProperty, value);
    }

    public IReadOnlyList<TimeRange>? KeptRanges
    {
        get => GetValue(KeptRangesProperty);
        set => SetValue(KeptRangesProperty, value);
    }

    public string? StatusText
    {
        get => GetValue(StatusTextProperty);
        set => SetValue(StatusTextProperty, value);
    }

    /// <summary>The part of the recording shown, shared with the timeline; null shows all of it.</summary>
    public TimelineViewport? Viewport
    {
        get => GetValue(ViewportProperty);
        set => SetValue(ViewportProperty, value);
    }

    /// <summary>True while a waveform is drawn, rather than the status text; for tests and accessibility.</summary>
    internal bool IsShowingWaveform => Peaks != null && DurationMs > 0;

    /// <summary>The number of pixel columns with sound drawn in the last build; for tests.</summary>
    internal int DrawnColumns { get; private set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PeaksProperty || change.Property == DurationMsProperty || change.Property == KeptRangesProperty
            || change.Property == BoundsProperty)
        {
            _waveform = null;
        }
        else if (change.Property == ViewportProperty)
        {
            if (change.OldValue is TimelineViewport old)
            {
                old.Changed -= OnViewportChanged;
            }

            if (change.NewValue is TimelineViewport viewport && VisualRoot != null)
            {
                viewport.Changed += OnViewportChanged;
            }

            _waveform = null;
            InvalidateVisual();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (Viewport is { } viewport)
        {
            viewport.Changed -= OnViewportChanged;
            viewport.Changed += OnViewportChanged;
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (Viewport is { } viewport)
        {
            viewport.Changed -= OnViewportChanged;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Viewport is { } viewport
            && viewport.Wheel(e.Delta.X, e.Delta.Y, e.KeyModifiers.HasFlag(KeyModifiers.Control), MsAt(e.GetPosition(this).X)))
        {
            e.Handled = true;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || DurationMs <= 0 || _dragging)
        {
            return;
        }

        var x = point.Position.X;
        e.Handled = true;
        if (e.ClickCount == 2 && KeptRangeAt((long)MsAt(x)) is { } block)
        {
            InMs = block.StartMs;
            OutMs = block.EndMs;
            return;
        }

        _dragging = true;
        _selecting = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _moved = false;
        _pressX = x;
        _selectAnchorMs = (long)MsAt(x);
        e.Pointer.Capture(this);
        SeekStarted?.Invoke(this, EventArgs.Empty);
        DragTo(x);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var x = e.GetPosition(this).X;
        if (_dragging)
        {
            DragTo(x);
            return;
        }

        _hoverX = x;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverX = null;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
        {
            return;
        }

        var x = e.GetPosition(this).X;
        DragTo(x);
        if (_selecting && !_moved)
        {
            ExtendSelection(_selectAnchorMs);
        }

        e.Pointer.Capture(null);
        EndDrag();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndDrag();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var width = Bounds.Width;
        var height = Bounds.Height;
        var lane = new Rect(EditTimeline.TRACK_PADDING, 0, Math.Max(0, width - (2 * EditTimeline.TRACK_PADDING)), height);
        if (lane.Width <= 0 || lane.Height <= 0)
        {
            return;
        }

        var palette = _palette ??= new Palette(this);
        context.DrawRectangle(palette.Track, null, lane, LANE_CORNER, LANE_CORNER);

        var duration = DurationMs;
        if (Peaks is not { } peaks || duration <= 0)
        {
            DrawStatus(context, palette, lane);
            return;
        }

        DrawCutShade(context, palette, lane, width, duration);
        DrawSelection(context, palette, lane, width);

        var waveform = _waveform ??= Build(peaks, width, lane);
        context.DrawGeometry(null, palette.CutPen, waveform.Cut);
        context.DrawGeometry(null, palette.KeptPen, waveform.Kept);

        if (_hoverX is { } hoverX && !_dragging && hoverX >= lane.Left && hoverX <= lane.Right)
        {
            var hoverLineX = XAt(MsAt(hoverX), width);
            context.DrawLine(palette.HoverPen, new Point(hoverLineX, 0), new Point(hoverLineX, height));
        }

        if (InView(PositionMs))
        {
            var x = XAt(PositionMs, width);
            context.DrawLine(palette.PlayheadPen, new Point(x, 0), new Point(x, height));
        }
    }

    /// <summary>The source moment under <paramref name="x"/>, within the part shown: the timeline's mapping.</summary>
    private double MsAt(double x)
    {
        var (startMs, lengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);
        return EditTimeline.MsAtX(x, Bounds.Width, startMs, lengthMs);
    }

    private double XAt(double ms, double width)
    {
        var (startMs, lengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);
        return EditTimeline.XAtMs(ms, width, startMs, lengthMs);
    }

    private bool InView(double ms)
    {
        var (startMs, lengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);
        return ms >= startMs && ms <= startMs + lengthMs;
    }

    private void OnViewportChanged(object? sender, EventArgs e)
    {
        _waveform = null;
        InvalidateVisual();
    }

    private void DragTo(double x)
    {
        var ms = MsAt(x);
        if (!_selecting)
        {
            PositionMs = ms;
            InvalidateVisual();
            return;
        }

        // As on the timeline, a Shift-press selects nothing until the pointer moves: a Shift-click extends instead.
        if (!_moved && Math.Abs(x - _pressX) < DRAG_THRESHOLD)
        {
            return;
        }

        _moved = true;
        InMs = Math.Min(_selectAnchorMs, (long)ms);
        OutMs = Math.Max(_selectAnchorMs, (long)ms);
        PositionMs = (long)ms;
        InvalidateVisual();
    }

    /// <summary>A Shift-click without a drag: moves whichever end of the selection makes it reach the click.</summary>
    private void ExtendSelection(long ms)
    {
        if (InMs is { } inMs && ms > inMs)
        {
            OutMs = ms;
            return;
        }

        InMs = ms;
        if (OutMs <= ms)
        {
            OutMs = null;
        }
    }

    private void EndDrag()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        _selecting = false;
        SeekEnded?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private TimeRange? KeptRangeAt(long ms)
    {
        foreach (var range in KeptRanges ?? [])
        {
            if (range.Contains(ms))
            {
                return range;
            }
        }

        return null;
    }

    /// <summary>The timeline's hatch behind each cut part, so a cut reads as one block down both lanes.</summary>
    private void DrawCutShade(DrawingContext context, Palette palette, Rect lane, double width, double duration)
    {
        if (KeptRanges is not { Count: > 0 } kept)
        {
            return;
        }

        var previousEnd = 0L;
        for (var index = 0; index <= kept.Count; index++)
        {
            var nextStart = index < kept.Count ? kept[index].StartMs : (long)duration;
            var left = XAt(previousEnd, width);
            var right = XAt(nextStart, width);
            if (right > left)
            {
                // Fainter than the timeline's, so the cut part's own faded sound still reads over it.
                using (context.PushOpacity(CUT_HATCH_OPACITY))
                {
                    EditTimeline.DrawHatch(context, new Rect(left, lane.Top, right - left, lane.Height), palette.HatchPen);
                }
            }

            if (index < kept.Count)
            {
                previousEnd = kept[index].EndMs;
            }
        }
    }

    private void DrawSelection(DrawingContext context, Palette palette, Rect lane, double width)
    {
        if (InMs is { } inMs && OutMs is { } outMs && outMs > inMs)
        {
            var left = XAt(inMs, width);
            var right = XAt(outMs, width);
            context.DrawRectangle(palette.Selection, null, new Rect(left, lane.Top, right - left, lane.Height));
            DrawMark(inMs);
            DrawMark(outMs);
        }
        else if (InMs is { } openIn)
        {
            DrawMark(openIn);
        }

        void DrawMark(long ms)
        {
            if (InView(ms))
            {
                var x = XAt(ms, width);
                context.DrawLine(palette.MarkPen, new Point(x, lane.Top), new Point(x, lane.Bottom));
            }
        }
    }

    private (Geometry Kept, Geometry Cut) Build(AudioPeaks peaks, double width, Rect lane)
    {
        var kept = KeptRanges ?? [];
        var middle = lane.Center.Y;
        var halfHeight = Math.Max(1, (lane.Height / 2) - LANE_INSET);
        var loudest = peaks.Loudest;
        var gain = loudest >= MIN_NORMALISE_LEVEL ? 1 / loudest : 1;
        var (shownStartMs, shownLengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);

        StreamGeometry keptGeometry = new();
        StreamGeometry cutGeometry = new();
        var columns = 0;
        using (var keptContext = keptGeometry.Open())
        using (var cutContext = cutGeometry.Open())
        {
            var first = (int)Math.Floor(lane.Left);
            var last = (int)Math.Ceiling(lane.Right);
            for (var column = first; column < last; column++)
            {
                var startMs = EditTimeline.MsAtX(column, width, shownStartMs, shownLengthMs);
                var endMs = EditTimeline.MsAtX(column + 1, width, shownStartMs, shownLengthMs);
                if (endMs <= startMs)
                {
                    continue;
                }

                var (minimum, maximum) = peaks.Between(startMs, endMs);
                var top = middle - (Math.Min(1, maximum * gain) * halfHeight);
                var bottom = middle - (Math.Max(-1, minimum * gain) * halfHeight);

                // At least a pixel, so silence still reads as a line along the middle rather than nothing.
                if (bottom - top < 1)
                {
                    top = middle - 0.5;
                    bottom = middle + 0.5;
                }

                var x = column + 0.5;
                var target = IsKept(kept, (startMs + endMs) / 2) ? keptContext : cutContext;
                target.BeginFigure(new Point(x, top), false);
                target.LineTo(new Point(x, bottom));
                target.EndFigure(false);
                columns++;
            }
        }

        DrawnColumns = columns;
        return (keptGeometry, cutGeometry);
    }

    private static bool IsKept(IReadOnlyList<TimeRange> kept, double ms)
    {
        foreach (var range in kept)
        {
            if (range.Contains((long)ms))
            {
                return true;
            }
        }

        return false;
    }

    private void DrawStatus(DrawingContext context, Palette palette, Rect lane)
    {
        var text = StatusText;
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        if (_status is not { } status || status.Text != text)
        {
            status = (text, new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, STATUS_FONT_SIZE, palette.Muted));
            _status = status;
        }

        var formatted = status.Formatted;
        context.DrawText(formatted, new Point(lane.Center.X - (formatted.Width / 2), lane.Center.Y - (formatted.Height / 2)));
    }

    /// <summary>The theme's brushes and pens, looked up once per theme.</summary>
    private sealed class Palette(WaveformLane owner)
    {
        public IBrush Track { get; } = owner.ResolveBrush(TRACK_BRUSH_KEY, Color.FromRgb(0x15, 0x17, 0x1B));

        public IBrush Muted { get; } = owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C));

        public IBrush Selection { get; } = owner.ResolveBrush(SELECTION_BRUSH_KEY, Color.FromArgb(0x59, 0x5E, 0xA0, 0xFF));

        public Pen HatchPen { get; } = new(owner.ResolveBrush(FAINT_BRUSH_KEY, Color.FromRgb(0x5C, 0x62, 0x70)), 1);

        public Pen KeptPen { get; } = new(owner.ResolveBrush(ACCENT_BRUSH_KEY, Color.FromRgb(0x5E, 0xA0, 0xFF)), 1);

        public Pen MarkPen { get; } = new(owner.ResolveBrush(ACCENT_BRUSH_KEY, Color.FromRgb(0x5E, 0xA0, 0xFF)), MARK_THICKNESS);

        public Pen CutPen { get; } = new(owner.ResolveBrush(FAINT_BRUSH_KEY, Color.FromRgb(0x5C, 0x62, 0x70)), 1);

        public Pen HoverPen { get; } = new(owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C)), 1);

        public Pen PlayheadPen { get; } = new(owner.ResolveBrush(FOREGROUND_BRUSH_KEY, Colors.White), PLAYHEAD_THICKNESS);
    }
}
