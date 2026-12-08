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
/// selection, the split points and the playhead run through it. With no waveform it says why (<see cref="StatusText"/>)
/// instead.
/// </summary>
/// <remarks>
/// A muted stretch is drawn flat, under a hatch and the word "Muted", as the saved result will be silent there; the
/// quiet parts found by Find quiet parts are banded in amber with the word "Quiet", as suggestions to remove.
/// </remarks>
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
/// timeline's handles. Dragged to either edge of a zoomed view, it scrolls both lanes on (<see cref="LaneAutoScroll"/>).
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
    private const double PLAYHEAD_HALO = 4;
    private const double KEPT_EDGE = 0.75;
    private const double HALF_COLUMN = 0.5;
    private const double SPLIT_GAP = 3;
    private const double SPLIT_NOTCH = 4;
    private const byte KEPT_FILL_ALPHA = 0xB8;
    private const byte CUT_FILL_ALPHA = 0x90;
    private const byte CENTRE_ALPHA = 0x60;
    private const byte HALO_ALPHA = 0x99;
    private const byte QUIET_FILL_ALPHA = 0x38;
    private const byte MUTED_FILL_ALPHA = 0x30;
    private const double QUIET_EDGE = 1.5;
    private const double LABEL_FONT_SIZE = 10.5;
    private const double LABEL_ROOM = 10;
    private const double LABEL_TOP = 3;
    private const string MUTED_LABEL = "Muted";
    private const string QUIET_LABEL = "Quiet";
    private const double SHAPE_THICKNESS = 1.5;
    private const double SHAPE_HANDLE_RADIUS = 4.5;
    private const double SHAPE_GRAB = 7;
    private const double SHAPE_STEP_PX = 3;

    /// <summary>The loudest the volume line shows: louder parts sit on the lane's top edge.</summary>
    private const double SHAPE_TOP_GAIN = 1.5;

    /// <summary>Below this, the loudest sample is not scaled up: near-silence stays flat instead of becoming noise.</summary>
    private const float MIN_NORMALISE_LEVEL = 0.02f;

    private const string TRACK_BRUSH_KEY = "TileMediaBackgroundBrush";
    private const string FAINT_BRUSH_KEY = "FaintForegroundBrush";
    private const string MUTED_BRUSH_KEY = "MutedForegroundBrush";
    private const string ACCENT_BRUSH_KEY = "AccentForegroundBrush";
    private const string FOREGROUND_BRUSH_KEY = "ForegroundBrush";
    private const string SELECTION_BRUSH_KEY = "AccentGlowBrush";
    private const string HALO_BRUSH_KEY = "PanelBackgroundBrush";
    private const string QUIET_BRUSH_KEY = "BannerForegroundBrush";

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

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> SegmentsProperty =
        AvaloniaProperty.Register<WaveformLane, IReadOnlyList<TimeRange>?>(nameof(Segments));

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> MutedRangesProperty =
        AvaloniaProperty.Register<WaveformLane, IReadOnlyList<TimeRange>?>(nameof(MutedRanges));

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> QuietRangesProperty =
        AvaloniaProperty.Register<WaveformLane, IReadOnlyList<TimeRange>?>(nameof(QuietRanges));

    public static readonly StyledProperty<string?> StatusTextProperty =
        AvaloniaProperty.Register<WaveformLane, string?>(nameof(StatusText));

    public static readonly StyledProperty<EditDecisionList?> EditsProperty =
        AvaloniaProperty.Register<WaveformLane, EditDecisionList?>(nameof(Edits));

    public static readonly StyledProperty<TimelineViewport?> ViewportProperty =
        AvaloniaProperty.Register<WaveformLane, TimelineViewport?>(nameof(Viewport));

    private readonly Cursor _seekCursor = new(StandardCursorType.Hand);
    private readonly Cursor _volumeCursor = new(StandardCursorType.SizeNorthSouth);
    private readonly Cursor _fadeCursor = new(StandardCursorType.SizeWestEast);
    private readonly LaneAutoScroll _autoScroll;

    private Palette? _palette;
    private (Geometry Kept, Geometry Cut, Geometry Muted)? _waveform;
    private (string Text, FormattedText Formatted)? _status;
    private bool _dragging;
    private bool _selecting;
    private bool _moved;
    private double _pressX;
    private long _selectAnchorMs;
    private double? _hoverX;
    private ShapeGrab? _shapeGrab;

    static WaveformLane()
    {
        AffectsRender<WaveformLane>(
            PeaksProperty, DurationMsProperty, PositionMsProperty, InMsProperty, OutMsProperty, KeptRangesProperty, SegmentsProperty,
            StatusTextProperty, MutedRangesProperty, QuietRangesProperty, EditsProperty);
    }

    /// <remarks>The cursor is made here, not in the static constructor, which can run before the platform exists.</remarks>
    public WaveformLane()
    {
        _autoScroll = new LaneAutoScroll(() => Viewport, DragTo);
        Cursor = _seekCursor;
        ActualThemeVariantChanged += (_, _) =>
        {
            _palette = null;
            _status = null;
            InvalidateVisual();
        };

        // Ahead of the menu's own handler, as on the timeline: the menu opens knowing where.
        ContextRequested += OnContextRequested;
    }

    /// <summary>A press on the lane: the playhead is about to follow the pointer.</summary>
    public event EventHandler? SeekStarted;

    /// <summary>The pointer was let go (or lost); the playhead has settled.</summary>
    public event EventHandler? SeekEnded;

    /// <summary>The lane menu is about to open over <see cref="PartClickedEventArgs.SourceMs"/>, as on the timeline.</summary>
    public event EventHandler<PartClickedEventArgs>? MenuRequested;

    /// <summary>A sound fade handle was dragged: that edge of a part now fades over the length given (0: no fade).</summary>
    public event EventHandler<PartFadeDraggedEventArgs>? PartFadeDragged;

    /// <summary>A part's volume line was dragged up or down: the part now plays at the gain given.</summary>
    public event EventHandler<PartVolumeDraggedEventArgs>? PartVolumeDragged;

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

    /// <summary>The kept ranges divided at their split points, drawn as gaps through the sound as on the timeline.</summary>
    public IReadOnlyList<TimeRange>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    /// <summary>Where the edit mutes the sound: drawn flat and hatched, with the word "Muted".</summary>
    public IReadOnlyList<TimeRange>? MutedRanges
    {
        get => GetValue(MutedRangesProperty);
        set => SetValue(MutedRangesProperty, value);
    }

    /// <summary>The quiet parts suggested for removal: banded in amber, with the word "Quiet".</summary>
    public IReadOnlyList<TimeRange>? QuietRanges
    {
        get => GetValue(QuietRangesProperty);
        set => SetValue(QuietRangesProperty, value);
    }

    public string? StatusText
    {
        get => GetValue(StatusTextProperty);
        set => SetValue(StatusTextProperty, value);
    }

    /// <summary>The edit, for the volume line and the sound fades drawn over each part; null draws neither.</summary>
    public EditDecisionList? Edits
    {
        get => GetValue(EditsProperty);
        set => SetValue(EditsProperty, value);
    }

    /// <summary>The part of the recording shown, shared with the timeline; null shows all of it.</summary>
    public TimelineViewport? Viewport
    {
        get => GetValue(ViewportProperty);
        set => SetValue(ViewportProperty, value);
    }

    /// <summary>Scrolls a zoomed view while a drag is at its edge; for tests to step by hand.</summary>
    internal LaneAutoScroll AutoScroll => _autoScroll;

    /// <summary>True while a waveform is drawn, rather than the status text; for tests and accessibility.</summary>
    internal bool IsShowingWaveform => Peaks != null && DurationMs > 0;

    /// <summary>The number of pixel columns with sound drawn in the last build; for tests.</summary>
    internal int DrawnColumns { get; private set; }

    /// <summary>The split points drawn in the last redraw; for tests.</summary>
    internal int DrawnSplits { get; private set; }

    /// <summary>The fade handles drawn in the last redraw; for tests.</summary>
    internal int DrawnHandles { get; private set; }

    /// <summary>The muted stretches drawn in the last redraw; for tests.</summary>
    internal int DrawnMuted { get; private set; }

    /// <summary>The quiet parts drawn in the last redraw; for tests.</summary>
    internal int DrawnQuiet { get; private set; }

    /// <summary>The pixel columns drawn flat because they are muted, in the last build; for tests.</summary>
    internal int DrawnMutedColumns { get; private set; }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == PeaksProperty || change.Property == DurationMsProperty || change.Property == KeptRangesProperty
            || change.Property == BoundsProperty || change.Property == MutedRangesProperty)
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
        _autoScroll.Stop();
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
        if (BeginShapeDrag(point.Position))
        {
            e.Pointer.Capture(this);
            return;
        }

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
        if (_shapeGrab != null)
        {
            ShapeDragTo(e.GetPosition(this));
            return;
        }

        if (_dragging)
        {
            DragTo(x);
            _autoScroll.Track(x, Bounds.Width);
            return;
        }

        _hoverX = x;
        Cursor = ShapeAt(e.GetPosition(this)) switch
        {
            null => _seekCursor,
            { Edge: null } => _volumeCursor,
            _ => _fadeCursor
        };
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
        if (_shapeGrab != null)
        {
            ShapeDragTo(e.GetPosition(this));
            EndShapeDrag();
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }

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
        EndShapeDrag();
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
        DrawQuiet(context, palette, lane, width);
        DrawSelection(context, palette, lane, width);

        context.DrawLine(palette.CentrePen, new Point(lane.Left, lane.Center.Y), new Point(lane.Right, lane.Center.Y));
        var waveform = _waveform ??= Build(peaks, width, lane);
        context.DrawGeometry(palette.CutFill, null, waveform.Cut);
        context.DrawGeometry(palette.KeptFill, palette.KeptPen, waveform.Kept);
        context.DrawGeometry(palette.MutedWave, null, waveform.Muted);
        DrawMuted(context, palette, lane, width);
        DrawSplits(context, palette, lane, width);
        DrawShape(context, palette, lane, width);

        if (_hoverX is { } hoverX && !_dragging && hoverX >= lane.Left && hoverX <= lane.Right)
        {
            var hoverLineX = XAt(MsAt(hoverX), width);
            context.DrawLine(palette.HoverPen, new Point(hoverLineX, 0), new Point(hoverLineX, height));
        }

        if (InView(PositionMs))
        {
            // Haloed like the timeline's, so the two read as one line through both lanes.
            var x = XAt(PositionMs, width);
            context.DrawLine(palette.PlayheadHaloPen, new Point(x, 0), new Point(x, height));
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

    /// <summary>Tells the window where the menu is opening: under the pointer, or at the playhead from the keyboard.</summary>
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DurationMs <= 0)
        {
            return;
        }

        var ms = e.TryGetPosition(this, out var point) ? MsAt(point.X) : PositionMs;
        var usable = Bounds.Width - (2 * EditTimeline.TRACK_PADDING);
        var (_, lengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);
        var reachMs = usable <= 0 ? 0 : (long)Math.Ceiling(EditTimeline.HIT_SLOP * lengthMs / usable);
        MenuRequested?.Invoke(this, new PartClickedEventArgs((long)ms, reachMs));
    }

    /// <summary>
    /// Each split point as a gap through the sound with a notch at either edge, as the timeline draws it, so the parts
    /// read as the same pieces down both lanes.
    /// </summary>
    private void DrawSplits(DrawingContext context, Palette palette, Rect lane, double width)
    {
        var segments = Segments ?? [];
        var drawn = 0;
        for (var index = 1; index < segments.Count; index++)
        {
            var split = segments[index].StartMs;
            if (segments[index - 1].EndMs != split || !InView(split))
            {
                continue;
            }

            var x = XAt(split, width);
            context.DrawRectangle(palette.Track, null, new Rect(x - (SPLIT_GAP / 2), lane.Top, SPLIT_GAP, lane.Height));
            using (context.PushTransform(Matrix.CreateTranslation(x, lane.Top)))
            {
                context.DrawGeometry(palette.Accent, null, palette.NotchDown);
            }

            using (context.PushTransform(Matrix.CreateTranslation(x, lane.Bottom)))
            {
                context.DrawGeometry(palette.Accent, null, palette.NotchUp);
            }

            drawn++;
        }

        DrawnSplits = drawn;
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
        _autoScroll.Stop();
        SeekEnded?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>The part under <paramref name="ms"/>: a segment when the kept ranges are divided, else the kept range.</summary>
    private TimeRange? KeptRangeAt(long ms)
    {
        foreach (var range in Segments ?? KeptRanges ?? [])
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

    /// <summary>
    /// The waveform as filled shapes: one outline per run of kept or cut columns, along the peaks and back along the
    /// troughs, so it reads as one smooth body rather than a comb of lines.
    /// </summary>
    private (Geometry Kept, Geometry Cut, Geometry Muted) Build(AudioPeaks peaks, double width, Rect lane)
    {
        var kept = KeptRanges ?? [];
        var muted = MutedRanges ?? [];
        var middle = lane.Center.Y;
        var halfHeight = Math.Max(1, (lane.Height / 2) - LANE_INSET);
        var loudest = peaks.Loudest;
        var gain = loudest >= MIN_NORMALISE_LEVEL ? 1 / loudest : 1;
        var (shownStartMs, shownLengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);

        List<Column> columns = [];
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

            var middleMs = (startMs + endMs) / 2;
            var kind = !IsIn(kept, middleMs) ? ColumnKind.Cut : IsIn(muted, middleMs) ? ColumnKind.Muted : ColumnKind.Kept;

            // At least a pixel, so silence still reads as a line along the middle rather than nothing; a muted column
            // is that line whatever its sound, as the saved result is silent there.
            if (bottom - top < 1 || kind == ColumnKind.Muted)
            {
                top = middle - 1;
                bottom = middle + 1;
            }

            columns.Add(new Column(column + 0.5, top, bottom, kind));
        }

        StreamGeometry keptGeometry = new();
        StreamGeometry cutGeometry = new();
        StreamGeometry mutedGeometry = new();
        using (var keptContext = keptGeometry.Open())
        using (var cutContext = cutGeometry.Open())
        using (var mutedContext = mutedGeometry.Open())
        {
            var runStart = 0;
            for (var index = 1; index <= columns.Count; index++)
            {
                if (index < columns.Count && columns[index].Kind == columns[runStart].Kind)
                {
                    continue;
                }

                var target = columns[runStart].Kind switch
                {
                    ColumnKind.Kept => keptContext,
                    ColumnKind.Muted => mutedContext,
                    _ => cutContext
                };
                AddRun(target, columns, runStart, index);
                runStart = index;
            }
        }

        DrawnColumns = columns.Count;
        DrawnMutedColumns = columns.Count(column => column.Kind == ColumnKind.Muted);
        return (keptGeometry, cutGeometry, mutedGeometry);
    }

    /// <summary>One filled outline over columns <paramref name="start"/> up to <paramref name="end"/>, half a column wider each side.</summary>
    private static void AddRun(StreamGeometryContext target, List<Column> columns, int start, int end)
    {
        if (end <= start)
        {
            return;
        }

        target.BeginFigure(new Point(columns[start].X - HALF_COLUMN, columns[start].Top), true);
        for (var index = start; index < end; index++)
        {
            target.LineTo(new Point(columns[index].X, columns[index].Top));
        }

        target.LineTo(new Point(columns[end - 1].X + HALF_COLUMN, columns[end - 1].Top));
        target.LineTo(new Point(columns[end - 1].X + HALF_COLUMN, columns[end - 1].Bottom));
        for (var index = end - 1; index >= start; index--)
        {
            target.LineTo(new Point(columns[index].X, columns[index].Bottom));
        }

        target.LineTo(new Point(columns[start].X - HALF_COLUMN, columns[start].Bottom));
        target.EndFigure(true);
    }

    private static bool IsIn(IReadOnlyList<TimeRange> ranges, double ms)
    {
        foreach (var range in ranges)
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

    private IBrush Accent() => this.ResolveBrush(ACCENT_BRUSH_KEY, Color.FromRgb(0x5E, 0xA0, 0xFF));

    private IBrush Faint() => this.ResolveBrush(FAINT_BRUSH_KEY, Color.FromRgb(0x5C, 0x62, 0x70));

    private IBrush Quiet() => this.ResolveBrush(QUIET_BRUSH_KEY, Color.FromRgb(0xE8, 0xA3, 0x3A));

    /// <summary>
    /// The muted stretches of what is kept: a hatch over each, in the muted colour, and the word "Muted" where it fits,
    /// so a part that will be silent reads as one at a glance.
    /// </summary>
    private void DrawMuted(DrawingContext context, Palette palette, Rect lane, double width)
    {
        var drawn = 0;
        foreach (var range in Visible(MutedRanges, KeptRanges))
        {
            var band = Band(range, lane, width);
            if (band.Width <= 0)
            {
                continue;
            }

            context.DrawRectangle(palette.MutedFill, null, band);
            EditTimeline.DrawHatch(context, band, palette.MutedHatchPen);
            context.DrawLine(palette.MutedEdgePen, band.TopLeft, band.BottomLeft);
            context.DrawLine(palette.MutedEdgePen, band.TopRight, band.BottomRight);
            DrawLabel(context, palette.MutedLabel, band);
            drawn++;
        }

        DrawnMuted = drawn;
    }

    /// <summary>The quiet parts suggested: an amber band with an edge either side and the word "Quiet" where it fits.</summary>
    private void DrawQuiet(DrawingContext context, Palette palette, Rect lane, double width)
    {
        var drawn = 0;
        foreach (var range in QuietRanges ?? [])
        {
            var band = Band(range, lane, width);
            if (band.Width <= 0)
            {
                continue;
            }

            context.DrawRectangle(palette.QuietFill, null, band);
            context.DrawLine(palette.QuietEdgePen, band.TopLeft, band.BottomLeft);
            context.DrawLine(palette.QuietEdgePen, band.TopRight, band.BottomRight);
            DrawLabel(context, palette.QuietLabel, band, atBottom: true);
            drawn++;
        }

        DrawnQuiet = drawn;
    }

    /// <summary>A range's band across the lane, cut to the part shown; empty when none of it is in view.</summary>
    private Rect Band(TimeRange range, Rect lane, double width)
    {
        var left = Math.Max(lane.Left, XAt(range.StartMs, width));
        var right = Math.Min(lane.Right, XAt(range.EndMs, width));
        return right > left ? new Rect(left, lane.Top, right - left, lane.Height) : default;
    }

    /// <summary>
    /// A word at the top of a band (or at its bottom, so "Quiet" never sits on a "Muted" over the same stretch), when
    /// the band is wide enough to hold it.
    /// </summary>
    private static void DrawLabel(DrawingContext context, FormattedText label, Rect band, bool atBottom = false)
    {
        if (band.Width >= label.Width + LABEL_ROOM)
        {
            var top = atBottom ? band.Bottom - label.Height - LABEL_TOP : band.Top + LABEL_TOP;
            context.DrawText(label, new Point(band.Center.X - (label.Width / 2), top));
        }
    }

    /// <summary>The parts of <paramref name="ranges"/> inside the kept ranges: a muted stretch that is cut is not drawn.</summary>
    private static IEnumerable<TimeRange> Visible(IReadOnlyList<TimeRange>? ranges, IReadOnlyList<TimeRange>? kept)
    {
        foreach (var range in ranges ?? [])
        {
            foreach (var part in kept ?? [])
            {
                var from = Math.Max(range.StartMs, part.StartMs);
                var to = Math.Min(range.EndMs, part.EndMs);
                if (to > from)
                {
                    yield return new TimeRange(from, to);
                }
            }
        }
    }

    /// <summary>
    /// A press on a fade handle or on a part's volume line takes hold of it, rather than the playhead; false when the
    /// press is on neither.
    /// </summary>
    internal bool BeginShapeDrag(Point point)
    {
        _shapeGrab = ShapeAt(point);
        return _shapeGrab != null;
    }

    /// <summary>The fade handle or volume line under <paramref name="point"/>, or null.</summary>
    private ShapeGrab? ShapeAt(Point point)
    {
        if (Edits is not { } edits || Peaks == null || DurationMs <= 0)
        {
            return null;
        }

        var lane = LaneRect();
        var width = Bounds.Width;
        foreach (var part in edits.Segments)
        {
            foreach (var handle in Handles(edits, part, lane, width))
            {
                if (Math.Abs(handle.Centre.X - point.X) <= SHAPE_GRAB && Math.Abs(handle.Centre.Y - point.Y) <= SHAPE_GRAB)
                {
                    return new ShapeGrab(part, handle.Edge);
                }
            }
        }

        var ms = (long)MsAt(point.X);
        foreach (var part in edits.Segments)
        {
            if (part.Contains(ms) && Math.Abs(GainY(SoundShaping.GainAt(edits, ms), lane) - point.Y) <= SHAPE_GRAB / 2)
            {
                return new ShapeGrab(part, null);
            }
        }

        return null;
    }

    /// <summary>Moves what <see cref="BeginShapeDrag"/> took hold of to <paramref name="point"/>.</summary>
    internal void ShapeDragTo(Point point)
    {
        if (_shapeGrab is not { } grab)
        {
            return;
        }

        var part = grab.Part;
        if (grab.Edge is { } edge)
        {
            var ms = (long)MsAt(point.X);
            var length = Math.Clamp(edge == FadeEdge.In ? ms - part.StartMs : part.EndMs - ms, 0, part.LengthMs);
            PartFadeDragged?.Invoke(
                this,
                new PartFadeDraggedEventArgs(edge == FadeEdge.In ? part.StartMs : part.EndMs, edge, length < SoundShaping.MIN_FADE_MS ? 0 : length));
        }
        else
        {
            PartVolumeDragged?.Invoke(this, new PartVolumeDraggedEventArgs(part, GainAtY(point.Y, LaneRect())));
        }

        InvalidateVisual();
    }

    /// <summary>Lets go of a fade handle or volume line.</summary>
    internal void EndShapeDrag() => _shapeGrab = null;

    /// <summary>The y of <paramref name="gain"/> on the volume line: silence at the bottom, as recorded in the middle.</summary>
    private static double GainY(double gain, Rect lane)
    {
        var usable = lane.Height - (2 * LANE_INSET);
        return lane.Bottom - LANE_INSET - (Math.Clamp(gain / SHAPE_TOP_GAIN, 0, 1) * usable);
    }

    /// <summary>The gain at <paramref name="y"/> on the volume line, to a whole percent.</summary>
    private static double GainAtY(double y, Rect lane)
    {
        var usable = Math.Max(1, lane.Height - (2 * LANE_INSET));
        return Math.Round(Math.Clamp((lane.Bottom - LANE_INSET - y) / usable, 0, 1) * SHAPE_TOP_GAIN, 2);
    }

    private Rect LaneRect() =>
        new(EditTimeline.TRACK_PADDING, 0, Math.Max(0, Bounds.Width - (2 * EditTimeline.TRACK_PADDING)), Bounds.Height);

    /// <summary>
    /// Over every kept part: its volume line, sloping to the bottom where its sound fades, and a round handle at either
    /// end of the line, which drags a fade in from that edge.
    /// </summary>
    private void DrawShape(DrawingContext context, Palette palette, Rect lane, double width)
    {
        var handles = 0;
        if (Edits is { } edits)
        {
            foreach (var part in edits.Segments)
            {
                var left = Math.Max(lane.Left, XAt(part.StartMs, width));
                var right = Math.Min(lane.Right, XAt(part.EndMs, width));
                if (right - left < 2)
                {
                    continue;
                }

                StreamGeometry line = new();
                using (var geometry = line.Open())
                {
                    for (var x = left; ; x = Math.Min(right, x + SHAPE_STEP_PX))
                    {
                        var ms = Math.Clamp(MsAt(x), part.StartMs, part.EndMs);
                        var y = GainY(SoundShaping.GainAt(edits, ms), lane);
                        if (x == left)
                        {
                            geometry.BeginFigure(new Point(x, y), false);
                        }
                        else
                        {
                            geometry.LineTo(new Point(x, y));
                        }

                        if (x >= right)
                        {
                            break;
                        }
                    }

                    geometry.EndFigure(false);
                }

                context.DrawGeometry(null, palette.ShapePen, line);
                foreach (var handle in Handles(edits, part, lane, width))
                {
                    context.DrawEllipse(palette.ShapeFill, palette.ShapePen, handle.Centre, SHAPE_HANDLE_RADIUS, SHAPE_HANDLE_RADIUS);
                    handles++;
                }
            }
        }

        DrawnHandles = handles;
    }

    /// <summary>A part's two fade handles: on its volume line, in from each edge by that edge's fade, when in view.</summary>
    private List<(Point Centre, FadeEdge Edge)> Handles(EditDecisionList edits, TimeRange part, Rect lane, double width)
    {
        List<(Point Centre, FadeEdge Edge)> handles = [];
        var y = Math.Max(lane.Top + SHAPE_HANDLE_RADIUS, GainY(edits.VolumeAt(part.StartMs + (part.LengthMs / 2)), lane));
        var inMs = part.StartMs + (edits.PartFadeAt(part.StartMs, FadeEdge.In)?.LengthMs ?? 0);
        var outMs = part.EndMs - (edits.PartFadeAt(part.EndMs, FadeEdge.Out)?.LengthMs ?? 0);
        var inX = XAt(inMs, width) + SHAPE_HANDLE_RADIUS;
        var outX = XAt(outMs, width) - SHAPE_HANDLE_RADIUS;
        if (outX - inX < 2 * SHAPE_HANDLE_RADIUS)
        {
            // Too narrow to hold both apart: a part this small is faded from the Sound page instead.
            return handles;
        }

        if (inX >= lane.Left && inX <= lane.Right)
        {
            handles.Add((new Point(inX, y), FadeEdge.In));
        }

        if (outX >= lane.Left && outX <= lane.Right)
        {
            handles.Add((new Point(outX, y), FadeEdge.Out));
        }

        return handles;
    }

    /// <summary>What a press on the volume line took hold of: a part's fade at one edge, or (no edge) its volume.</summary>
    private sealed record ShapeGrab(TimeRange Part, FadeEdge? Edge);

    /// <summary>What a pixel column of the waveform shows: kept sound, cut sound, or kept but muted.</summary>
    private enum ColumnKind
    {
        Kept,
        Cut,
        Muted,
    }

    /// <summary>One pixel column of the waveform: its middle, its peak and trough, and what it shows.</summary>
    private readonly record struct Column(double X, double Top, double Bottom, ColumnKind Kind);

    /// <summary>The theme's brushes and pens, looked up once per theme.</summary>
    private sealed class Palette(WaveformLane owner)
    {
        public IBrush Track { get; } = owner.ResolveBrush(TRACK_BRUSH_KEY, Color.FromRgb(0x15, 0x17, 0x1B));

        public IBrush Muted { get; } = owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C));

        public IBrush Selection { get; } = owner.ResolveBrush(SELECTION_BRUSH_KEY, Color.FromArgb(0x59, 0x5E, 0xA0, 0xFF));

        public Pen HatchPen { get; } = new(owner.Faint(), 1);

        public IBrush KeptFill { get; } = EditTimeline.WithAlpha(owner.Accent(), KEPT_FILL_ALPHA);

        public Pen KeptPen { get; } = new(owner.Accent(), KEPT_EDGE);

        public IBrush CutFill { get; } = EditTimeline.WithAlpha(owner.Faint(), CUT_FILL_ALPHA);

        public Pen CentrePen { get; } = new(EditTimeline.WithAlpha(owner.Faint(), CENTRE_ALPHA), 1);

        public Pen MarkPen { get; } = new(owner.Accent(), MARK_THICKNESS);

        public IBrush Accent { get; } = owner.Accent();

        /// <summary>A split point's notch at the top of the lane, pointing down into it.</summary>
        public Geometry NotchDown { get; } = Notch(SPLIT_NOTCH);

        /// <summary>The same notch at the bottom of the lane, pointing up.</summary>
        public Geometry NotchUp { get; } = Notch(-SPLIT_NOTCH);

        public Pen HoverPen { get; } = new(owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C)), 1);

        public Pen PlayheadPen { get; } = new(owner.ResolveBrush(FOREGROUND_BRUSH_KEY, Colors.White), PLAYHEAD_THICKNESS);

        public IBrush MutedWave { get; } = owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C));

        public IBrush MutedFill { get; } = EditTimeline.WithAlpha(owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C)), MUTED_FILL_ALPHA);

        public Pen MutedHatchPen { get; } = new(owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C)), 1);

        public Pen MutedEdgePen { get; } = new(owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C)), 1);

        public FormattedText MutedLabel { get; } = Label(MUTED_LABEL, owner.ResolveBrush(FOREGROUND_BRUSH_KEY, Colors.White));

        public IBrush QuietFill { get; } = EditTimeline.WithAlpha(owner.Quiet(), QUIET_FILL_ALPHA);

        public Pen QuietEdgePen { get; } = new(owner.Quiet(), QUIET_EDGE);

        public FormattedText QuietLabel { get; } = Label(QUIET_LABEL, owner.Quiet());

        public Pen ShapePen { get; } = new(owner.ResolveBrush(FOREGROUND_BRUSH_KEY, Colors.White), SHAPE_THICKNESS);

        public IBrush ShapeFill { get; } = owner.ResolveBrush(HALO_BRUSH_KEY, Color.FromRgb(0x19, 0x1B, 0x20));

        public Pen PlayheadHaloPen { get; } =
            new(EditTimeline.WithAlpha(owner.ResolveBrush(HALO_BRUSH_KEY, Color.FromRgb(0x19, 0x1B, 0x20)), HALO_ALPHA), PLAYHEAD_THICKNESS + PLAYHEAD_HALO);

        private static FormattedText Label(string text, IBrush brush) =>
            new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold), LABEL_FONT_SIZE, brush);

        /// <summary>A small triangle at the origin, <paramref name="depth"/> deep: down when positive, up when negative.</summary>
        private static StreamGeometry Notch(double depth)
        {
            StreamGeometry notch = new();
            using (var geometry = notch.Open())
            {
                geometry.BeginFigure(new Point(-SPLIT_NOTCH, 0), true);
                geometry.LineTo(new Point(SPLIT_NOTCH, 0));
                geometry.LineTo(new Point(0, depth));
                geometry.EndFigure(true);
            }

            return notch;
        }
    }
}
