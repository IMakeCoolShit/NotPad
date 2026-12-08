using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;

namespace NotPad.Views.Controls;

/// <summary>
/// The recording editor's timeline: a time ruler, the whole source as a track with the kept parts filled and the cut
/// parts hatched, handles at the outer ends of what is kept, the in/out flags, and a playhead.
/// </summary>
/// <remarks>
/// <para>
/// Everything is in source time, as in the editor's ViewModel, so a cut part stays where it was and reads as removed
/// rather than the track closing up under the pointer. Drawn by hand rather than built from a slider and rectangles:
/// one control keeps the marks, the ranges and the playhead on one scale with no layout pass between them.
/// </para>
/// <para>
/// Gestures: a press or drag scrubs; Shift-drag selects; the end handles trim (one <see cref="TrimRequested"/> when
/// let go, so a drag is one undo step); the flags move the marks; a click that does not drag is a
/// <see cref="PartClicked"/>, which selects the part under it once there are several; a double-click selects the part
/// under it whatever there is. Split points (where <see cref="Segments"/> touch) are drawn as gaps in the strip; near
/// one, a round × shows on it, and a click on that is a <see cref="JoinRequested"/>. A right-click raises
/// <see cref="MenuRequested"/> with the moment under it, before the lanes' menu opens. Cuts are labelled as the cuts
/// list names them ("Cut 1", "Trimmed"). Every drag moves the playhead with it, between <see cref="SeekStarted"/> and
/// <see cref="SeekEnded"/>, so the preview shows the frame being dragged to. Brushes, pens, shapes and ruler labels
/// are built once per theme and size.
/// </para>
/// <para>
/// It shows the part of the recording its <see cref="Viewport"/> shows (all of it without one), shared with the sound
/// lane: Ctrl+wheel zooms about the pointer, the wheel scrolls a zoomed view, and anything outside it is not drawn. A
/// drag taken to either edge of a zoomed view scrolls it on (<see cref="LaneAutoScroll"/>).
/// </para>
/// <para>
/// With a <see cref="Filmstrip"/> the track is a strip of thumbnails: the kept parts in full, outlined in the accent,
/// the cut parts veiled and hatched over their pictures. The playhead is haloed so it shows over any picture.
/// </para>
/// </remarks>
internal sealed partial class EditTimeline : Control
{
    /// <summary>Space left and right of the track, so the handles at either end are not clipped.</summary>
    internal const double TRACK_PADDING = 8;

    /// <summary>How near a handle or flag, in pixels, a press grabs it.</summary>
    internal const double HIT_SLOP = 6;

    /// <summary>The top of the track, below the ruler.</summary>
    internal const double TRACK_TOP = 20;

    private const double MIN_HEIGHT = 56;
    private const double RULER_HEIGHT = 16;
    private const double TRACK_BOTTOM_GAP = 4;
    private const double TRACK_CORNER = 5;
    private const double HATCH_SPACING = 6;
    private const double KEPT_OUTLINE = 2;
    private const double PLAYHEAD_THICKNESS = 2;
    private const double PLAYHEAD_HALO = 4;
    private const double PLAYHEAD_HALF_WIDTH = 6;
    private const double PLAYHEAD_HEAD_HEIGHT = 8;
    private const double MARK_THICKNESS = 2;
    private const double FLAG_WIDTH = 8;
    private const double FLAG_HEIGHT = 8;
    private const double HANDLE_WIDTH = 10;
    private const double HANDLE_HOVER_GROWTH = 2;
    private const double HANDLE_OVERHANG = 2;
    private const double HANDLE_CORNER = 3;
    private const double GRIP_INSET = 8;
    private const double GRIP_GAP = 1.5;
    private const double SELECTION_OUTLINE = 2.5;
    private const double TILE_SEPARATOR = 1;
    private const double SPLIT_GAP = 3;
    private const double SPLIT_NOTCH = 4;
    private const double JOIN_REACH = 10;
    private const double JOIN_RADIUS = 7;
    private const double JOIN_HIT_SLOP = 2;
    private const double JOIN_CROSS = 2.5;
    private const double JOIN_CROSS_THICKNESS = 1.5;
    private const double JOIN_HOT_GROWTH = 1.5;
    private const byte CUT_VEIL_ALPHA = 0xD0;
    private const byte HALO_ALPHA = 0x99;
    private const byte TILE_SEPARATOR_ALPHA = 0x80;
    private const double MAJOR_TICK_HEIGHT = 5;
    private const double MINOR_TICK_HEIGHT = 3;
    private const int MINOR_TICKS_PER_MAJOR = 5;
    private const double MIN_MAJOR_SPACING = 72;
    private const double MIN_MINOR_SPACING = 8;
    private const double LABEL_FONT_SIZE = 10;
    private const double LABEL_GAP = 3;
    private const double LABEL_PADDING = 4;
    private const double CUT_LABEL_MIN_WIDTH = 40;
    private const double SPEED_BAND_HEIGHT = 15;

    /// <summary>
    /// The band is solid, so its words sit on one even colour whatever the thumbnails under it show: see-through, a
    /// bright picture beneath washed the dark words out in the dark theme.
    /// </summary>
    private const byte SPEED_BAND_ALPHA = 0xFF;
    private const string SPEED_LABEL_FORMAT = "» {0} faster";
    private const string SLOW_LABEL_FORMAT = "« {0} slow motion";
    private const string RAMP_LABEL_SUFFIX = " · eased";
    private const double DRAG_THRESHOLD = 3;
    private const long WHOLE_SECOND_MS = 1000;
    private const string CUT_LABEL_FORMAT = "Cut {0}";
    private const string TRIMMED_LABEL = "Trimmed";
    private const string CUT_SUFFIX = " (cut)";
    private const string JOIN_LABEL = "Join the two parts";

    private const string TRACK_BRUSH_KEY = "TileMediaBackgroundBrush";
    private const string FAINT_BRUSH_KEY = "FaintForegroundBrush";
    private const string MUTED_BRUSH_KEY = "MutedForegroundBrush";
    private const string KEPT_BRUSH_KEY = "AccentTintStrongBrush";
    private const string ACCENT_BRUSH_KEY = "AccentForegroundBrush";
    private const string SELECTION_BRUSH_KEY = "AccentGlowBrush";
    private const string FOREGROUND_BRUSH_KEY = "ForegroundBrush";
    private const string LABEL_BACKGROUND_KEY = "PanelBackgroundBrush";
    private const string ON_ACCENT_BRUSH_KEY = "OnAccentBrush";

    /// <summary>Ruler steps, smallest first; the first one far enough apart to label is used.</summary>
    private static readonly long[] _rulerSteps = [100, 200, 500, 1_000, 2_000, 5_000, 10_000, 15_000, 30_000, 60_000, 120_000, 300_000, 600_000, 900_000, 1_800_000, 3_600_000];

    public static readonly StyledProperty<double> DurationMsProperty =
        AvaloniaProperty.Register<EditTimeline, double>(nameof(DurationMs));

    public static readonly StyledProperty<double> PositionMsProperty =
        AvaloniaProperty.Register<EditTimeline, double>(nameof(PositionMs), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<long?> InMsProperty =
        AvaloniaProperty.Register<EditTimeline, long?>(nameof(InMs), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<long?> OutMsProperty =
        AvaloniaProperty.Register<EditTimeline, long?>(nameof(OutMs), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> KeptRangesProperty =
        AvaloniaProperty.Register<EditTimeline, IReadOnlyList<TimeRange>?>(nameof(KeptRanges));

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> SegmentsProperty =
        AvaloniaProperty.Register<EditTimeline, IReadOnlyList<TimeRange>?>(nameof(Segments));

    public static readonly StyledProperty<TimelineViewport?> ViewportProperty =
        AvaloniaProperty.Register<EditTimeline, TimelineViewport?>(nameof(Viewport));

    public static readonly StyledProperty<EditorFilmstrip?> FilmstripProperty =
        AvaloniaProperty.Register<EditTimeline, EditorFilmstrip?>(nameof(Filmstrip));

    public static readonly StyledProperty<IReadOnlyList<long>?> SnapTargetsProperty =
        AvaloniaProperty.Register<EditTimeline, IReadOnlyList<long>?>(nameof(SnapTargets));

    public static readonly StyledProperty<IReadOnlyList<SpeedRange>?> SpedUpRangesProperty =
        AvaloniaProperty.Register<EditTimeline, IReadOnlyList<SpeedRange>?>(nameof(SpedUpRanges));

    private readonly Cursor _scrubCursor = new(StandardCursorType.Hand);
    private readonly Cursor _resizeCursor = new(StandardCursorType.SizeWestEast);
    private readonly List<RulerTick> _ruler = [];
    private readonly List<long> _wantedThumbnails = [];
    private readonly LaneAutoScroll _autoScroll;

    private Palette? _palette;
    private Shapes? _shapes;
    private (double Width, double StartMs, double LengthMs) _rulerFor;
    private DragKind _drag;
    private bool _snapOn = true;
    private long? _snappedMs;
    private long _pressPlayheadMs;
    private double _pressX;
    private long _selectAnchorMs;
    private long _trimDragMs;
    private bool _moved;
    private double? _hoverX;
    private DragKind _hoverGrab;
    private (string Text, FormattedText Formatted)? _pointerLabel;
    private long? _hoverSplitMs;
    private bool _hoverOnJoin;

    static EditTimeline()
    {
        AffectsRender<EditTimeline>(
            DurationMsProperty, PositionMsProperty, InMsProperty, OutMsProperty, KeptRangesProperty, SegmentsProperty, SpedUpRangesProperty, PartOrderProperty);
        MinHeightProperty.OverrideDefaultValue<EditTimeline>(MIN_HEIGHT);
    }

    /// <summary>Redraws in the new theme's colours: everything cached from the old theme is dropped.</summary>
    /// <remarks>The cursors are made here, not in the static constructor, which can run before the platform exists.</remarks>
    public EditTimeline()
    {
        _autoScroll = new LaneAutoScroll(() => Viewport, DragTo);
        Cursor = _scrubCursor;
        ActualThemeVariantChanged += (_, _) =>
        {
            _palette = null;
            _ruler.Clear();
            _pointerLabel = null;
            InvalidateVisual();
        };

        // Ahead of the menu's own handler, which is added once the window sets the menu: it opens knowing where.
        ContextRequested += OnContextRequested;
    }

    /// <summary>A press on the track: the playhead is about to follow the pointer.</summary>
    public event EventHandler? SeekStarted;

    /// <summary>The pointer was let go (or lost); the playhead has settled.</summary>
    public event EventHandler? SeekEnded;

    /// <summary>An end handle was dragged and let go somewhere new. Raised before <see cref="SeekEnded"/>.</summary>
    public event EventHandler<TrimRequestedEventArgs>? TrimRequested;

    /// <summary>A click that did not drag, at the source moment given. Raised before <see cref="SeekEnded"/>.</summary>
    public event EventHandler<PartClickedEventArgs>? PartClicked;

    /// <summary>The × over a split point was clicked: join the parts either side of it, at <see cref="PartClickedEventArgs.SourceMs"/>.</summary>
    public event EventHandler<PartClickedEventArgs>? JoinRequested;

    /// <summary>
    /// The lane menu is about to open over <see cref="PartClickedEventArgs.SourceMs"/> (the playhead, from the keyboard);
    /// raised before it opens, so what it offers can depend on what is there.
    /// </summary>
    public event EventHandler<PartClickedEventArgs>? MenuRequested;

    private enum DragKind
    {
        None,
        Scrub,
        Select,
        MoveIn,
        MoveOut,
        TrimStart,
        TrimEnd,
        MovePart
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

    /// <summary>The kept ranges divided at their split points; null or the same as <see cref="KeptRanges"/> without any.</summary>
    public IReadOnlyList<TimeRange>? Segments
    {
        get => GetValue(SegmentsProperty);
        set => SetValue(SegmentsProperty, value);
    }

    /// <summary>The part of the recording shown, shared with the sound lane; null shows all of it.</summary>
    public TimelineViewport? Viewport
    {
        get => GetValue(ViewportProperty);
        set => SetValue(ViewportProperty, value);
    }

    /// <summary>The thumbnails drawn along the track; none, and the track is drawn plain.</summary>
    public EditorFilmstrip? Filmstrip
    {
        get => GetValue(FilmstripProperty);
        set => SetValue(FilmstripProperty, value);
    }

    /// <summary>The parts played faster, drawn as a labelled band along the bottom of the track.</summary>
    /// <summary>The moments a drag snaps to (see <see cref="TimelineSnap"/>): edges, marks, captions, voice-overs.</summary>
    public IReadOnlyList<long>? SnapTargets
    {
        get => GetValue(SnapTargetsProperty);
        set => SetValue(SnapTargetsProperty, value);
    }

    /// <summary>Where the drag under way has snapped, in source time, or null; for tests.</summary>
    internal long? SnappedMs => _snappedMs;

    public IReadOnlyList<SpeedRange>? SpedUpRanges
    {
        get => GetValue(SpedUpRangesProperty);
        set => SetValue(SpedUpRangesProperty, value);
    }

    /// <summary>Scrolls a zoomed view while a drag is at its edge; for tests to step by hand.</summary>
    internal LaneAutoScroll AutoScroll => _autoScroll;

    /// <summary>The split point whose × is showing, because the pointer is near it; for tests.</summary>
    internal long? HoveredSplitMs => _hoverSplitMs;

    /// <summary>The thumbnails the last redraw asked the filmstrip for, most wanted first; for tests.</summary>
    internal IReadOnlyList<long> WantedThumbnails => _wantedThumbnails;

    /// <summary>The source moment under <paramref name="x"/> with the whole recording shown, clamped to it.</summary>
    internal static double MsAtX(double x, double width, double durationMs) => MsAtX(x, width, 0, durationMs);

    /// <summary>The source moment under <paramref name="x"/> with <paramref name="lengthMs"/> from <paramref name="startMs"/> shown, clamped to that.</summary>
    internal static double MsAtX(double x, double width, double startMs, double lengthMs)
    {
        var usable = width - (2 * TRACK_PADDING);
        if (usable <= 0 || lengthMs <= 0)
        {
            return startMs;
        }

        return startMs + (Math.Clamp((x - TRACK_PADDING) / usable, 0, 1) * lengthMs);
    }

    /// <summary>Where <paramref name="ms"/> is drawn with the whole recording shown, clamped to the track.</summary>
    internal static double XAtMs(double ms, double width, double durationMs) => XAtMs(ms, width, 0, durationMs);

    /// <summary>Where <paramref name="ms"/> is drawn with <paramref name="lengthMs"/> from <paramref name="startMs"/> shown, clamped to the track.</summary>
    internal static double XAtMs(double ms, double width, double startMs, double lengthMs)
    {
        var usable = Math.Max(0, width - (2 * TRACK_PADDING));
        if (lengthMs <= 0)
        {
            return TRACK_PADDING;
        }

        return TRACK_PADDING + (Math.Clamp((ms - startMs) / lengthMs, 0, 1) * usable);
    }

    /// <summary>The part shown: the viewport's, or the whole recording without one.</summary>
    internal static (double StartMs, double LengthMs) ShownPart(TimelineViewport? viewport, double durationMs) =>
        viewport is { LengthMs: > 0 } shown && durationMs > 0 ? (shown.StartMs, Math.Min(shown.LengthMs, durationMs)) : (0, durationMs);

    /// <summary>The ruler's step for the part shown now; for tests.</summary>
    internal long ShownRulerStepMs => RulerStepMs(Bounds.Width, ShownPart(Viewport, DurationMs).LengthMs);

    /// <summary>The ruler's step: the smallest "nice" interval whose labels are at least a label's width apart.</summary>
    internal static long RulerStepMs(double width, double durationMs)
    {
        var usable = width - (2 * TRACK_PADDING);
        if (usable <= 0 || durationMs <= 0)
        {
            return _rulerSteps[^1];
        }

        foreach (var step in _rulerSteps)
        {
            if (step / durationMs * usable >= MIN_MAJOR_SPACING)
            {
                return step;
            }
        }

        return _rulerSteps[^1];
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ViewportProperty)
        {
            if (change.OldValue is TimelineViewport old)
            {
                old.Changed -= OnViewportChanged;
            }

            if (change.NewValue is TimelineViewport viewport && VisualRoot != null)
            {
                viewport.Changed += OnViewportChanged;
            }

            InvalidateVisual();
        }
        else if (change.Property == FilmstripProperty)
        {
            if (change.OldValue is EditorFilmstrip old)
            {
                old.Changed -= OnViewportChanged;
            }

            if (change.NewValue is EditorFilmstrip filmstrip && VisualRoot != null)
            {
                filmstrip.Changed += OnViewportChanged;
            }

            _wantedThumbnails.Clear();
            InvalidateVisual();
        }
        else if (change.Property == SegmentsProperty)
        {
            // A split joined or cut away takes its × with it; the next pointer move finds whatever is near now.
            _hoverSplitMs = null;
            _hoverOnJoin = false;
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

        if (Filmstrip is { } filmstrip)
        {
            filmstrip.Changed -= OnViewportChanged;
            filmstrip.Changed += OnViewportChanged;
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

        if (Filmstrip is { } filmstrip)
        {
            filmstrip.Changed -= OnViewportChanged;
        }
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Viewport is { } viewport
            && viewport.Wheel(e.Delta.X, e.Delta.Y, e.KeyModifiers.HasFlag(KeyModifiers.Control), MsAt(e.GetPosition(this).X, Bounds.Width)))
        {
            e.Handled = true;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed || DurationMs <= 0 || _drag != DragKind.None)
        {
            return;
        }

        var x = point.Position.X;
        e.Handled = true;
        if (JoinButtonAt(point.Position) is { } split)
        {
            JoinRequested?.Invoke(this, new PartClickedEventArgs(split));
            _hoverSplitMs = null;
            _hoverOnJoin = false;
            InvalidateVisual();
            return;
        }

        if (MoveGripAt(point.Position) is { } moving)
        {
            StartMove(moving, x, e.Pointer);
            return;
        }

        if (e.ClickCount == 2 && SegmentAt((long)MsAt(x, Bounds.Width)) is { } block)
        {
            InMs = block.StartMs;
            OutMs = block.EndMs;
            return;
        }

        _drag = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? DragKind.Select : HitTest(x);
        _snapOn = TimelineSnap.IsOn(e.KeyModifiers);
        _pressPlayheadMs = (long)PositionMs;
        _pressX = x;
        _selectAnchorMs = (long)MsAt(x, Bounds.Width);
        _moved = false;
        e.Pointer.Capture(this);
        SeekStarted?.Invoke(this, EventArgs.Empty);
        Grab();
        DragTo(x);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var x = e.GetPosition(this).X;
        if (_drag != DragKind.None)
        {
            _snapOn = TimelineSnap.IsOn(e.KeyModifiers);
            DragTo(x);
            _autoScroll.Track(x, Bounds.Width);
            return;
        }

        _hoverX = x;
        _hoverGrab = HitTest(x);
        _hoverSplitMs = _hoverGrab is DragKind.Scrub ? SplitPointNear(x, JOIN_REACH) : null;
        _hoverOnJoin = JoinButtonAt(e.GetPosition(this)) != null;
        _hoverOnGrip = MoveGripAt(e.GetPosition(this)) != null;
        Cursor = _hoverOnGrip ? _moveCursor : _hoverGrab is DragKind.Scrub ? _scrubCursor : _resizeCursor;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hoverX = null;
        _hoverGrab = DragKind.None;
        _hoverSplitMs = null;
        _hoverOnJoin = false;
        _hoverOnGrip = false;
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag == DragKind.None)
        {
            return;
        }

        var x = e.GetPosition(this).X;
        DragTo(x);
        if (_drag == DragKind.Select && !_moved)
        {
            ExtendSelection(_selectAnchorMs);
        }
        else if (_drag == DragKind.Scrub && !_moved)
        {
            PartClicked?.Invoke(this, new PartClickedEventArgs((long)MsAt(x, Bounds.Width)));
        }
        else if (_drag is DragKind.TrimStart or DragKind.TrimEnd && DraggedFrame() is { } frame && frame != CurrentFrame())
        {
            TrimRequested?.Invoke(this, new TrimRequestedEventArgs(frame));
        }
        else if (_drag == DragKind.MovePart && _moved)
        {
            FinishMove();
        }

        e.Pointer.Capture(null);
        EndDrag();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);

        // Lost before the release (another window, Alt+Tab): a trim in progress is dropped, not applied.
        EndDrag();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var width = Bounds.Width;
        var height = Bounds.Height;
        var duration = DurationMs;
        var trackRect = new Rect(TRACK_PADDING, TRACK_TOP, Math.Max(0, width - (2 * TRACK_PADDING)), Math.Max(0, height - TRACK_TOP - TRACK_BOTTOM_GAP));
        if (trackRect.Width <= 0 || trackRect.Height <= 0)
        {
            return;
        }

        var palette = _palette ??= new Palette(this);
        var shapes = _shapes ??= new Shapes();

        context.DrawRectangle(palette.Track, null, trackRect, TRACK_CORNER, TRACK_CORNER);
        if (duration <= 0)
        {
            // Nothing open yet: the empty track reads as a placeholder, not as everything cut.
            return;
        }

        var pointer = PointerTime(palette, width);
        DrawRuler(context, palette, width, duration, pointer?.Box);

        // The kept parts are tinted, the filmstrip is laid over them, and the cut parts are veiled and hatched on top,
        // so what is removed reads as removed whether or not its pictures have arrived.
        var kept = DisplayedKept();
        using (context.PushClip(new RoundedRect(trackRect, TRACK_CORNER)))
        {
            foreach (var range in kept)
            {
                context.DrawRectangle(palette.Kept, null, KeptRect(range, trackRect, width));
            }

            DrawFilmstrip(context, palette, trackRect, width, duration);
            DrawCuts(context, palette, trackRect, kept, width, duration);
            DrawParts(context, palette, shapes, trackRect, kept, width);
            DrawSpeeds(context, palette, trackRect, width);
            DrawOrder(context, palette, trackRect, width);
        }

        DrawSelection(context, palette, trackRect, width);
        DrawEndHandles(context, palette, trackRect, kept, width);
        DrawMarks(context, palette, shapes, trackRect, width);
        DrawJoinButton(context, palette, trackRect);
        DrawMoving(context, palette, trackRect, width);
        if (pointer is { } shown)
        {
            DrawPointerTime(context, palette, trackRect, shown);
        }

        if (_drag != DragKind.None && _snappedMs is { } snappedAt && InView(snappedAt))
        {
            TimelineSnap.DrawLine(context, palette.Accent, XAt(snappedAt, width), height);
        }

        DrawPlayhead(context, palette, shapes, width, height);
    }

    /// <summary>The source moment under <paramref name="x"/>, within the part shown.</summary>
    private double MsAt(double x, double width)
    {
        var (startMs, lengthMs) = ShownPart(Viewport, DurationMs);
        return MsAtX(x, width, startMs, lengthMs);
    }

    /// <summary>Where <paramref name="ms"/> is drawn, clamped to the track.</summary>
    private double XAt(double ms, double width)
    {
        var (startMs, lengthMs) = ShownPart(Viewport, DurationMs);
        return XAtMs(ms, width, startMs, lengthMs);
    }

    /// <summary>True when <paramref name="ms"/> is within the part shown, so a mark there is drawn and can be grabbed.</summary>
    private bool InView(double ms)
    {
        var (startMs, lengthMs) = ShownPart(Viewport, DurationMs);
        return ms >= startMs && ms <= startMs + lengthMs;
    }

    private void OnViewportChanged(object? sender, EventArgs e) => InvalidateVisual();

    /// <summary>Tells the window where the menu is opening: under the pointer, or at the playhead from the keyboard.</summary>
    private void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (DurationMs <= 0)
        {
            return;
        }

        var ms = e.TryGetPosition(this, out var point) ? MsAt(point.X, Bounds.Width) : PositionMs;
        MenuRequested?.Invoke(this, new PartClickedEventArgs((long)ms, ReachMs(JOIN_REACH)));
    }

    /// <summary><paramref name="pixels"/> across the track, in milliseconds of the part shown.</summary>
    private long ReachMs(double pixels)
    {
        var usable = Bounds.Width - (2 * TRACK_PADDING);
        var (_, lengthMs) = ShownPart(Viewport, DurationMs);
        return usable <= 0 ? 0 : (long)Math.Ceiling(pixels * lengthMs / usable);
    }

    /// <summary>Where the kept ranges are divided: the moments two segments touch.</summary>
    private IEnumerable<long> SplitPoints()
    {
        var segments = Segments ?? [];
        for (var index = 1; index < segments.Count; index++)
        {
            if (segments[index - 1].EndMs == segments[index].StartMs)
            {
                yield return segments[index].StartMs;
            }
        }
    }

    /// <summary>The split point drawn nearest <paramref name="x"/>, within <paramref name="reach"/> pixels and in view; else null.</summary>
    private long? SplitPointNear(double x, double reach)
    {
        long? nearest = null;
        var nearestDistance = reach;
        foreach (var split in SplitPoints())
        {
            var distance = Math.Abs(XAt(split, Bounds.Width) - x);
            if (InView(split) && distance <= nearestDistance)
            {
                nearest = split;
                nearestDistance = distance;
            }
        }

        return nearest;
    }

    /// <summary>The centre of the × that joins the split point at <paramref name="splitMs"/>: on the top edge of the track.</summary>
    private Point JoinButtonCentre(long splitMs) => new(XAt(splitMs, Bounds.Width), TRACK_TOP + JOIN_RADIUS + 1);

    /// <summary>The split point whose × is under <paramref name="point"/>, when one is showing; else null.</summary>
    private long? JoinButtonAt(Point point)
    {
        if (_hoverSplitMs is not { } split || _drag != DragKind.None)
        {
            return null;
        }

        var centre = JoinButtonCentre(split);
        var dx = point.X - centre.X;
        var dy = point.Y - centre.Y;
        var reach = JOIN_RADIUS + JOIN_HIT_SLOP;
        return (dx * dx) + (dy * dy) <= reach * reach ? split : null;
    }

    /// <summary>A round × on the split point the pointer is near: a click on it joins the parts either side.</summary>
    private void DrawJoinButton(DrawingContext context, Palette palette, Rect trackRect)
    {
        if (_hoverSplitMs is not { } split || _drag != DragKind.None || !InView(split) || trackRect.Height < (2 * JOIN_RADIUS) + 2)
        {
            return;
        }

        var centre = JoinButtonCentre(split);
        var radius = JOIN_RADIUS + (_hoverOnJoin ? JOIN_HOT_GROWTH : 0);
        context.DrawEllipse(_hoverOnJoin ? palette.Foreground : palette.Accent, palette.HeadHaloPen, centre, radius, radius);
        var cross = _hoverOnJoin ? palette.JoinCrossHotPen : palette.JoinCrossPen;
        context.DrawLine(cross, new Point(centre.X - JOIN_CROSS, centre.Y - JOIN_CROSS), new Point(centre.X + JOIN_CROSS, centre.Y + JOIN_CROSS));
        context.DrawLine(cross, new Point(centre.X - JOIN_CROSS, centre.Y + JOIN_CROSS), new Point(centre.X + JOIN_CROSS, centre.Y - JOIN_CROSS));
    }

    /// <summary>What a press at <paramref name="x"/> grabs: the nearest flag or end handle in reach, else the playhead.</summary>
    private DragKind HitTest(double x)
    {
        var width = Bounds.Width;
        var duration = DurationMs;
        if (duration <= 0)
        {
            return DragKind.Scrub;
        }

        var best = DragKind.Scrub;
        var bestDistance = HIT_SLOP;

        // Flags before handles: on a tie the mark, which can only be moved here, wins over the trim.
        Consider(InMs, DragKind.MoveIn);
        Consider(OutMs, DragKind.MoveOut);
        if (KeptRanges is { Count: > 0 } kept)
        {
            Consider(kept[0].StartMs, DragKind.TrimStart);
            Consider(kept[^1].EndMs, DragKind.TrimEnd);
        }

        return best;

        void Consider(long? ms, DragKind kind)
        {
            if (ms is not { } at || !InView(at))
            {
                return;
            }

            var distance = Math.Abs(XAt(at, width) - x);
            if (distance < bestDistance || (distance <= HIT_SLOP && best == DragKind.Scrub))
            {
                best = kind;
                bestDistance = distance;
            }
        }
    }

    /// <summary>
    /// What a drag of <paramref name="drag"/> snaps to: the marked part's own ends move with a drag that sets them, so
    /// that drag leaves them out rather than snapping to itself.
    /// </summary>
    private IEnumerable<long> SnapTargetsFor(DragKind drag) =>
        drag is DragKind.Select or DragKind.MoveIn or DragKind.MoveOut
            ? (SnapTargets ?? []).Where(target => target != InMs && target != OutMs)
            : SnapTargets ?? [];

    private void DragTo(double x)
    {
        var duration = DurationMs;
        var at = MsAt(x, Bounds.Width);
        _snappedMs = _snapOn && _drag is not DragKind.MovePart and not DragKind.None
            ? TimelineSnap.Nearest(at, SnapTargetsFor(_drag), ReachMs(TimelineSnap.REACH_PIXELS), _drag == DragKind.Scrub ? null : _pressPlayheadMs)
            : null;
        if (_snappedMs is { } snapped)
        {
            at = snapped;
        }

        var ms = (long)at;

        // A grab moves nothing until the pointer does: a click on or near a handle or flag is not a drag.
        if (_drag is not DragKind.Scrub and not DragKind.None)
        {
            if (!_moved && Math.Abs(x - _pressX) < DRAG_THRESHOLD)
            {
                return;
            }

            _moved = true;
        }

        switch (_drag)
        {
            case DragKind.Scrub:
                // A press that wanders is a scrub, not a click on a part.
                _moved |= Math.Abs(x - _pressX) >= DRAG_THRESHOLD;
                PositionMs = at;
                break;

            case DragKind.Select:
                InMs = Math.Min(_selectAnchorMs, ms);
                OutMs = Math.Max(_selectAnchorMs, ms);
                PositionMs = ms;
                break;

            case DragKind.MoveIn:
                var inMs = OutMs is { } outLimit ? Math.Min(ms, outLimit - 1) : ms;
                InMs = inMs;
                PositionMs = inMs;
                break;

            case DragKind.MoveOut:
                var outMs = InMs is { } inLimit ? Math.Max(ms, inLimit + 1) : ms;
                OutMs = outMs;
                PositionMs = outMs;
                break;

            case DragKind.TrimStart when CurrentFrame() is { } frame:
                // Never past the shortest result, but a frame already shorter than that is not pushed outwards.
                _trimDragMs = Math.Clamp(ms, 0, Math.Max(frame.StartMs, frame.EndMs - EditDecisionList.MIN_RESULT_MS));
                PositionMs = _trimDragMs;
                break;

            case DragKind.MovePart:
                _moveX = x;
                break;

            case DragKind.TrimEnd when CurrentFrame() is { } frame:
                var shortest = Math.Min(Math.Min(frame.EndMs, frame.StartMs + EditDecisionList.MIN_RESULT_MS), (long)duration);
                _trimDragMs = Math.Clamp(ms, shortest, Math.Max(shortest, (long)duration));

                // The last frame kept, which is what the result ends on, not the first one cut after it.
                PositionMs = Math.Max(frame.StartMs, _trimDragMs - 1);
                break;

            default:
                break;
        }

        InvalidateVisual();
    }

    /// <summary>
    /// Starts a grab where the grabbed handle or flag is, not where the press landed, so a click within reach of one
    /// changes nothing and a drag moves it from its own time.
    /// </summary>
    private void Grab()
    {
        switch (_drag)
        {
            case DragKind.MoveIn when InMs is { } inMs:
                PositionMs = inMs;
                break;

            case DragKind.MoveOut when OutMs is { } outMs:
                PositionMs = outMs;
                break;

            case DragKind.TrimStart when CurrentFrame() is { } frame:
                _trimDragMs = frame.StartMs;
                PositionMs = frame.StartMs;
                break;

            case DragKind.TrimEnd when CurrentFrame() is { } frame:
                _trimDragMs = frame.EndMs;
                PositionMs = Math.Max(frame.StartMs, frame.EndMs - 1);
                break;

            default:
                break;
        }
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
        if (_drag == DragKind.None)
        {
            return;
        }

        _drag = DragKind.None;
        _snappedMs = null;
        _autoScroll.Stop();
        SeekEnded?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>The outer ends of what is kept now, or null before anything is loaded.</summary>
    private TimeRange? CurrentFrame() =>
        KeptRanges is { Count: > 0 } kept ? new TimeRange(kept[0].StartMs, kept[^1].EndMs) : null;

    /// <summary>The outer ends an end-handle drag would leave, or null when no end handle is being dragged.</summary>
    private TimeRange? DraggedFrame() => (_drag, CurrentFrame()) switch
    {
        (DragKind.TrimStart, { } frame) => new TimeRange(_trimDragMs, frame.EndMs),
        (DragKind.TrimEnd, { } frame) => new TimeRange(frame.StartMs, _trimDragMs),
        _ => null
    };

    /// <summary>The kept ranges, or what they would be once the end handle being dragged is let go.</summary>
    private IReadOnlyList<TimeRange> DisplayedKept()
    {
        var kept = KeptRanges ?? [];
        return DraggedFrame() is { } frame ? EditDecisionList.Reframe(kept, frame.StartMs, frame.EndMs) : kept;
    }

    /// <summary>The part under <paramref name="ms"/>: a segment when the kept ranges are divided, else the kept range.</summary>
    private TimeRange? SegmentAt(long ms)
    {
        foreach (var range in Segments ?? [])
        {
            if (range.Contains(ms))
            {
                return range;
            }
        }

        return KeptRangeAt(ms);
    }

    /// <summary>The kept ranges <paramref name="kept"/> divided where the segments touch, the split points.</summary>
    private List<TimeRange> PartsOf(IReadOnlyList<TimeRange> kept)
    {
        var segments = Segments ?? [];
        List<TimeRange> parts = [];
        foreach (var range in kept)
        {
            var start = range.StartMs;
            for (var index = 1; index < segments.Count; index++)
            {
                var split = segments[index].StartMs;
                if (segments[index - 1].EndMs == split && split > start && split < range.EndMs)
                {
                    parts.Add(new TimeRange(start, split));
                    start = split;
                }
            }

            parts.Add(new TimeRange(start, range.EndMs));
        }

        return parts;
    }

    /// <summary>
    /// Each part outlined in the accent; where two parts touch (a split point) a gap is cut through the strip with a
    /// notch at either edge, so the parts read as separate pieces to click.
    /// </summary>
    private void DrawParts(DrawingContext context, Palette palette, Shapes shapes, Rect trackRect, IReadOnlyList<TimeRange> kept, double width)
    {
        var parts = PartsOf(kept);
        for (var index = 0; index < parts.Count; index++)
        {
            var rect = KeptRect(parts[index], trackRect, width);
            var splitBefore = index > 0 && parts[index - 1].EndMs == parts[index].StartMs;
            var splitAfter = index < parts.Count - 1 && parts[index + 1].StartMs == parts[index].EndMs;
            var left = rect.Left + (splitBefore ? SPLIT_GAP / 2 : 0);
            var right = rect.Right - (splitAfter ? SPLIT_GAP / 2 : 0);
            if (splitBefore)
            {
                context.DrawRectangle(palette.Track, null, new Rect(rect.Left - (SPLIT_GAP / 2), rect.Top, SPLIT_GAP, rect.Height));
            }

            if (right > left)
            {
                context.DrawRectangle(null, palette.KeptPen, new Rect(left, rect.Top, right - left, rect.Height).Deflate(KEPT_OUTLINE / 2), TRACK_CORNER, TRACK_CORNER);
            }

            if (splitBefore && InView(parts[index].StartMs))
            {
                using (context.PushTransform(Matrix.CreateTranslation(rect.Left, rect.Top)))
                {
                    context.DrawGeometry(palette.Accent, null, shapes.NotchDown);
                }

                using (context.PushTransform(Matrix.CreateTranslation(rect.Left, rect.Bottom)))
                {
                    context.DrawGeometry(palette.Accent, null, shapes.NotchUp);
                }
            }
        }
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

    private bool IsCut(long ms)
    {
        var kept = KeptRanges;
        return kept is { Count: > 0 } && KeptRangeAt(ms) == null && ms < DurationMs;
    }

    /// <summary>The ruler; a tick label the pointer's time label would sit on is left out rather than overprinted.</summary>
    private void DrawRuler(DrawingContext context, Palette palette, double width, double duration, Rect? keepClear)
    {
        var (startMs, lengthMs) = ShownPart(Viewport, duration);
        if (_ruler.Count == 0 || _rulerFor != (width, startMs, lengthMs))
        {
            BuildRuler(palette, width, duration, startMs, lengthMs);
        }

        foreach (var tick in _ruler)
        {
            var tickHeight = tick.Label == null ? MINOR_TICK_HEIGHT : MAJOR_TICK_HEIGHT;
            context.DrawLine(palette.TickPen, new Point(tick.X, RULER_HEIGHT - tickHeight), new Point(tick.X, RULER_HEIGHT));
            var origin = new Point(tick.X + LABEL_GAP, 0);
            if (tick.Label is { } label
                && origin.X + label.Width <= width
                && keepClear?.Intersects(new Rect(origin, new Size(label.Width, label.Height))) != true)
            {
                context.DrawText(label, origin);
            }
        }
    }

    /// <summary>The ticks over the part shown; zoomed in, the step shrinks so the labels stay about as far apart.</summary>
    private void BuildRuler(Palette palette, double width, double duration, double startMs, double lengthMs)
    {
        _ruler.Clear();
        _rulerFor = (width, startMs, lengthMs);

        var step = RulerStepMs(width, lengthMs);
        var usable = width - (2 * TRACK_PADDING);
        var minorStep = (double)step / MINOR_TICKS_PER_MAJOR;
        var drawMinor = minorStep / lengthMs * usable >= MIN_MINOR_SPACING;
        var last = Math.Min(duration, startMs + lengthMs);
        for (var index = (long)Math.Ceiling(startMs / minorStep); ; index++)
        {
            var ms = index * minorStep;
            if (ms > last)
            {
                break;
            }

            var major = index % MINOR_TICKS_PER_MAJOR == 0;
            if (!major && !drawMinor)
            {
                continue;
            }

            var label = major ? MakeText(FormatRulerTime((long)ms, step), palette.Muted) : null;
            _ruler.Add(new RulerTick(XAt(ms, width), label));
        }
    }

    private static string FormatRulerTime(long ms, long step) =>
        step % WHOLE_SECOND_MS == 0 ? DurationConverter.Format(ms) : DurationConverter.FormatTenths(ms);

    private Rect KeptRect(TimeRange range, Rect trackRect, double width)
    {
        var left = XAt(range.StartMs, width);
        var right = XAt(range.EndMs, width);
        return new Rect(left, trackRect.Top, Math.Max(1, right - left), trackRect.Height);
    }

    /// <summary>
    /// The thumbnails over the part shown, one per cell of the filmstrip's grid, each cropped to fill its cell so the
    /// strip has no gaps; asks the filmstrip for the cells it does not have yet, nearest the middle first.
    /// </summary>
    private void DrawFilmstrip(DrawingContext context, Palette palette, Rect trackRect, double width, double duration)
    {
        if (Filmstrip is not { } strip)
        {
            return;
        }

        var (startMs, lengthMs) = ShownPart(Viewport, duration);
        var usable = width - (2 * TRACK_PADDING);
        if (usable <= 0 || lengthMs <= 0)
        {
            return;
        }

        var pixelsPerMs = usable / lengthMs;
        var step = EditorFilmstrip.StepFor(trackRect.Height * strip.AspectRatio / pixelsPerMs);
        var endMs = Math.Min(duration, startMs + lengthMs);
        var middleMs = startMs + (lengthMs / 2);
        _wantedThumbnails.Clear();
        for (var key = (long)Math.Floor(startMs / step) * step; key < endMs; key += step)
        {
            var left = TRACK_PADDING + ((key - startMs) * pixelsPerMs);
            var right = TRACK_PADDING + ((Math.Min(key + step, duration) - startMs) * pixelsPerMs);
            var cell = new Rect(left, trackRect.Top, Math.Max(1, right - left), trackRect.Height);
            _wantedThumbnails.Add(key);
            if (strip.Find(key, step) is not { } picture || picture.PixelSize.Width <= 0 || picture.PixelSize.Height <= 0)
            {
                continue;
            }

            context.DrawImage(picture, CropToFill(picture.Size, cell.Size), cell);
            if (left > trackRect.Left)
            {
                context.DrawLine(palette.TileSeparatorPen, new Point(left, cell.Top), new Point(left, cell.Bottom));
            }
        }

        _wantedThumbnails.Sort((a, b) => Math.Abs(a + (step / 2) - middleMs).CompareTo(Math.Abs(b + (step / 2) - middleMs)));
        strip.Want(_wantedThumbnails);
    }

    /// <summary>The middle part of a picture <paramref name="source"/> big with the shape of <paramref name="target"/>.</summary>
    internal static Rect CropToFill(Size source, Size target)
    {
        if (source.Width <= 0 || source.Height <= 0 || target.Width <= 0 || target.Height <= 0)
        {
            return new Rect(source);
        }

        var targetAspect = target.Width / target.Height;
        if (source.Width / source.Height > targetAspect)
        {
            var cropWidth = source.Height * targetAspect;
            return new Rect((source.Width - cropWidth) / 2, 0, cropWidth, source.Height);
        }

        var cropHeight = source.Width / targetAspect;
        return new Rect(0, (source.Height - cropHeight) / 2, source.Width, cropHeight);
    }

    /// <summary>
    /// Each cut part veiled and hatched, with a faint "cut" where it is wide enough, so the hatch cannot read as "still
    /// loading".
    /// </summary>
    private void DrawCuts(DrawingContext context, Palette palette, Rect trackRect, IReadOnlyList<TimeRange> kept, double width, double duration)
    {
        var previousEnd = 0L;
        var cutNumber = 0;
        for (var index = 0; index <= kept.Count; index++)
        {
            // The gap before each kept part, then the one after the last.
            var nextStart = index < kept.Count ? kept[index].StartMs : (long)duration;
            var left = XAt(previousEnd, width);
            var right = XAt(nextStart, width);
            if (right > left)
            {
                var cut = new Rect(left, trackRect.Top, right - left, trackRect.Height);
                context.DrawRectangle(palette.CutVeil, null, cut);
                DrawHatch(context, cut, palette.HatchPen);
            }

            // Numbered as the cuts list numbers them, counting every cut between, shown or not.
            var isMiddle = previousEnd > 0 && nextStart < (long)duration && nextStart > previousEnd;
            if (isMiddle)
            {
                cutNumber++;
            }

            var label = right - left >= CUT_LABEL_MIN_WIDTH ? palette.CutLabel(isMiddle ? cutNumber : null) : null;
            // A trimmed end has a handle on its inner edge: its label keeps clear of it.
            var room = right - left - (isMiddle ? 0 : HANDLE_WIDTH);
            if (label != null && label.Width + (2 * LABEL_PADDING) <= room)
            {
                var labelLeft = previousEnd == 0 && !isMiddle ? left : left + (isMiddle ? 0 : HANDLE_WIDTH);
                var origin = new Point(
                    labelLeft + ((room - label.Width) / 2),
                    trackRect.Top + ((trackRect.Height - label.Height) / 2));
                context.DrawRectangle(palette.Track, null, new Rect(origin, new Size(label.Width, label.Height)).Inflate(new Thickness(LABEL_PADDING, 0)), TRACK_CORNER, TRACK_CORNER);
                context.DrawText(label, origin);
            }

            if (index < kept.Count)
            {
                previousEnd = kept[index].EndMs;
            }
        }
    }

    /// <summary>A band along the bottom of each sped-up part, "» 4x faster" on it where there is room.</summary>
    private void DrawSpeeds(DrawingContext context, Palette palette, Rect trackRect, double width)
    {
        if (SpedUpRanges is not { Count: > 0 } speeds)
        {
            return;
        }

        var height = Math.Min(SPEED_BAND_HEIGHT, trackRect.Height / 2);
        foreach (var shown in KeptShares(speeds))
        {
            var (speed, from, to) = shown;
            var left = XAt(from, width);
            var right = XAt(to, width);
            if (right <= left)
            {
                continue;
            }

            var band = new Rect(left, trackRect.Bottom - height, right - left, height);
            context.DrawRectangle(palette.SpeedBand, null, band);
            var label = palette.SpeedLabel(speed, band.Width - (2 * LABEL_PADDING));
            if (label != null)
            {
                context.DrawText(label, new Point(band.Left + ((band.Width - label.Width) / 2), band.Top + ((band.Height - label.Height) / 2)));
            }
        }
    }

    /// <summary>
    /// Each sped-up range's kept shares, in order: a cut through a sped-up part plays no part, so its band breaks there
    /// as the picture does. With no kept ranges known, the ranges as they are.
    /// </summary>
    private IEnumerable<(SpeedRange Speed, long FromMs, long ToMs)> KeptShares(IReadOnlyList<SpeedRange> speeds)
    {
        var kept = KeptRanges;
        foreach (var speed in speeds)
        {
            if (kept is not { Count: > 0 })
            {
                yield return (speed, speed.Range.StartMs, speed.Range.EndMs);
                continue;
            }

            foreach (var range in kept)
            {
                var from = Math.Max(range.StartMs, speed.Range.StartMs);
                var to = Math.Min(range.EndMs, speed.Range.EndMs);
                if (to > from)
                {
                    yield return (speed, from, to);
                }
            }
        }
    }

    private void DrawSelection(DrawingContext context, Palette palette, Rect trackRect, double width)
    {
        if (InMs is { } inMs && OutMs is { } outMs && outMs > inMs)
        {
            var left = XAt(inMs, width);
            var right = XAt(outMs, width);
            var rect = new Rect(left, trackRect.Top, right - left, trackRect.Height);
            context.DrawRectangle(palette.Selection, palette.SelectionPen, rect.Deflate(SELECTION_OUTLINE / 2));
        }
        else if (InMs is { } openIn && OutMs == null && PositionMs > openIn)
        {
            // Only In is set: tint up to the playhead, so the selection being made can be seen.
            var left = XAt(openIn, width);
            var right = XAt(PositionMs, width);
            context.DrawRectangle(palette.Selection, null, new Rect(left, trackRect.Top, right - left, trackRect.Height));
        }
    }

    private void DrawEndHandles(DrawingContext context, Palette palette, Rect trackRect, IReadOnlyList<TimeRange> kept, double width)
    {
        if (kept.Count == 0)
        {
            return;
        }

        DrawHandle(kept[0].StartMs, DragKind.TrimStart);
        DrawHandle(kept[^1].EndMs, DragKind.TrimEnd);

        // A tab standing proud of the track, with a grip; it swells under the pointer and while held.
        void DrawHandle(long ms, DragKind kind)
        {
            if (!InView(ms))
            {
                return;
            }

            var x = XAt(ms, width);
            var active = _drag == kind || (_drag == DragKind.None && _hoverGrab == kind);
            var handleWidth = HANDLE_WIDTH + (active ? HANDLE_HOVER_GROWTH : 0);
            var handle = new Rect(x - (handleWidth / 2), trackRect.Top - HANDLE_OVERHANG, handleWidth, trackRect.Height + (2 * HANDLE_OVERHANG));
            if (active)
            {
                context.DrawRectangle(palette.Selection, null, handle.Inflate(HANDLE_HOVER_GROWTH), HANDLE_CORNER + HANDLE_HOVER_GROWTH, HANDLE_CORNER + HANDLE_HOVER_GROWTH);
            }

            context.DrawRectangle(palette.Accent, null, handle, HANDLE_CORNER, HANDLE_CORNER);
            var gripTop = handle.Top + Math.Min(GRIP_INSET, handle.Height / 3);
            var gripBottom = handle.Bottom - Math.Min(GRIP_INSET, handle.Height / 3);
            context.DrawLine(palette.GripPen, new Point(x - GRIP_GAP, gripTop), new Point(x - GRIP_GAP, gripBottom));
            context.DrawLine(palette.GripPen, new Point(x + GRIP_GAP, gripTop), new Point(x + GRIP_GAP, gripBottom));
        }
    }

    private void DrawMarks(DrawingContext context, Palette palette, Shapes shapes, Rect trackRect, double width)
    {
        DrawMark(InMs, shapes.InFlag);
        DrawMark(OutMs, shapes.OutFlag);

        void DrawMark(long? mark, Geometry flag)
        {
            if (mark is not { } ms || !InView(ms))
            {
                return;
            }

            var x = XAt(ms, width);
            context.DrawLine(palette.MarkPen, new Point(x, trackRect.Top - FLAG_HEIGHT), new Point(x, trackRect.Bottom));
            using (context.PushTransform(Matrix.CreateTranslation(x, trackRect.Top - FLAG_HEIGHT)))
            {
                context.DrawGeometry(palette.Accent, null, flag);
            }
        }
    }

    /// <summary>
    /// The time under the pointer, or of what is being dragged, with where its label goes over the ruler; null when the
    /// pointer is elsewhere. A hover gets a line on the track too; a drag already has the playhead or a handle there.
    /// </summary>
    private PointerLabel? PointerTime(Palette palette, double width)
    {
        double ms;
        double? hoverLineX = null;
        if (_drag == DragKind.MovePart)
        {
            // The part being moved has its own label, where it will play.
            return null;
        }

        if (_drag != DragKind.None)
        {
            ms = DraggedFrame() is { } frame ? (_drag == DragKind.TrimStart ? frame.StartMs : frame.EndMs) : PositionMs;
        }
        else if (_hoverX is { } hoverX && hoverX >= 0 && hoverX <= width)
        {
            ms = MsAt(hoverX, width);
            hoverLineX = XAt(ms, width);
        }
        else
        {
            return null;
        }

        var joining = _hoverOnJoin && _drag == DragKind.None && _hoverSplitMs != null;
        if (joining)
        {
            ms = _hoverSplitMs!.Value;
            hoverLineX = null;
        }

        var text = joining
            ? JOIN_LABEL
            : DurationConverter.FormatTenths((long)ms) + (_drag == DragKind.None && IsCut((long)ms) ? CUT_SUFFIX : string.Empty);
        if (_pointerLabel is not { } cached || cached.Text != text)
        {
            _pointerLabel = cached = (text, MakeText(text, palette.Foreground));
        }

        var label = cached.Formatted;
        var x = Math.Clamp(XAt(ms, width) - (label.Width / 2), LABEL_PADDING, Math.Max(LABEL_PADDING, width - label.Width - LABEL_PADDING));
        return new PointerLabel(label, new Point(x, (RULER_HEIGHT - label.Height) / 2), new Rect(x - LABEL_PADDING, 0, label.Width + (2 * LABEL_PADDING), RULER_HEIGHT), hoverLineX);
    }

    private static void DrawPointerTime(DrawingContext context, Palette palette, Rect trackRect, PointerLabel pointer)
    {
        if (pointer.HoverLineX is { } lineX)
        {
            context.DrawLine(palette.HoverPen, new Point(lineX, trackRect.Top), new Point(lineX, trackRect.Bottom));
        }

        context.DrawRectangle(palette.LabelBackground, null, pointer.Box, TRACK_CORNER, TRACK_CORNER);
        context.DrawText(pointer.Label, pointer.Origin);
    }

    private void DrawPlayhead(DrawingContext context, Palette palette, Shapes shapes, double width, double height)
    {
        if (!InView(PositionMs))
        {
            return;
        }

        // A halo under the line keeps it visible over any picture in the filmstrip, light or dark.
        var x = XAt(PositionMs, width);
        var top = new Point(x, TRACK_TOP - PLAYHEAD_HEAD_HEIGHT);
        var bottom = new Point(x, height - 1);
        context.DrawLine(palette.PlayheadHaloPen, top, bottom);
        context.DrawLine(palette.PlayheadPen, top, bottom);
        using (context.PushTransform(Matrix.CreateTranslation(x, TRACK_TOP - PLAYHEAD_HEAD_HEIGHT)))
        {
            context.DrawGeometry(palette.Foreground, palette.HeadHaloPen, shapes.PlayheadHead);
        }
    }

    /// <summary>The diagonal hatch that marks what is cut; the sound lane draws its cut parts with it too.</summary>
    internal static void DrawHatch(DrawingContext context, Rect rect, Pen pen)
    {
        using (context.PushClip(rect))
        {
            for (var x = rect.Left - rect.Height; x < rect.Right; x += HATCH_SPACING)
            {
                context.DrawLine(pen, new Point(x, rect.Bottom), new Point(x + rect.Height, rect.Top));
            }
        }
    }

    /// <summary><paramref name="brush"/>'s colour at <paramref name="alpha"/>; a brush that is not a plain colour is used as it is.</summary>
    internal static IBrush WithAlpha(IBrush brush, byte alpha) =>
        brush is ISolidColorBrush solid ? new ImmutableSolidColorBrush(Color.FromArgb(alpha, solid.Color.R, solid.Color.G, solid.Color.B)) : brush;

    private static FormattedText MakeText(string text, IBrush brush, FontWeight weight = FontWeight.Normal) =>
        new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(FontFamily.Default, FontStyle.Normal, weight), LABEL_FONT_SIZE, brush);

    /// <summary>One ruler tick: where it is drawn, and its label when it is a major tick.</summary>
    private readonly record struct RulerTick(double X, FormattedText? Label);

    /// <summary>The pointer's time label, where it is drawn, the box behind it, and the hover line's x when hovering.</summary>
    private readonly record struct PointerLabel(FormattedText Label, Point Origin, Rect Box, double? HoverLineX);

    /// <summary>The theme's brushes and pens, looked up once per theme rather than on every redraw.</summary>
    private sealed class Palette
    {
        private readonly Dictionary<int, FormattedText> _cutLabels = [];
        private readonly Dictionary<(SpeedRange Speed, bool Short), FormattedText> _speedLabels = [];

        public Palette(EditTimeline owner)
        {
            Track = owner.ResolveBrush(TRACK_BRUSH_KEY, Color.FromRgb(0x15, 0x17, 0x1B));
            Muted = owner.ResolveBrush(MUTED_BRUSH_KEY, Color.FromRgb(0x8A, 0x90, 0x9C));
            Kept = owner.ResolveBrush(KEPT_BRUSH_KEY, Color.FromRgb(0x1D, 0x33, 0x54));
            Accent = owner.ResolveBrush(ACCENT_BRUSH_KEY, Color.FromRgb(0x5E, 0xA0, 0xFF));
            Selection = owner.ResolveBrush(SELECTION_BRUSH_KEY, Color.FromArgb(0x59, 0x5E, 0xA0, 0xFF));
            Foreground = owner.ResolveBrush(FOREGROUND_BRUSH_KEY, Colors.White);
            LabelBackground = owner.ResolveBrush(LABEL_BACKGROUND_KEY, Color.FromRgb(0x25, 0x25, 0x25));

            var faint = owner.ResolveBrush(FAINT_BRUSH_KEY, Color.FromRgb(0x5C, 0x62, 0x70));
            var halo = WithAlpha(LabelBackground, HALO_ALPHA);
            CutVeil = WithAlpha(Track, CUT_VEIL_ALPHA);
            HatchPen = new Pen(faint, 1);
            TickPen = new Pen(faint, 1);
            HoverPen = new Pen(Muted, 1);
            MarkPen = new Pen(Accent, MARK_THICKNESS);
            // In the text colour, not the accent the kept parts are outlined in, so a selected part stands out from the rest.
            SelectionPen = new Pen(Foreground, SELECTION_OUTLINE);
            KeptPen = new Pen(Accent, KEPT_OUTLINE);
            GripPen = new Pen(owner.ResolveBrush(ON_ACCENT_BRUSH_KEY, Color.FromRgb(0x0B, 0x12, 0x20)), 1);
            PlayheadPen = new Pen(Foreground, PLAYHEAD_THICKNESS);
            PlayheadHaloPen = new Pen(halo, PLAYHEAD_THICKNESS + PLAYHEAD_HALO);
            HeadHaloPen = new Pen(halo, 1);
            TileSeparatorPen = new Pen(WithAlpha(Track, TILE_SEPARATOR_ALPHA), TILE_SEPARATOR);
            JoinCrossPen = new Pen(owner.ResolveBrush(ON_ACCENT_BRUSH_KEY, Color.FromRgb(0x0B, 0x12, 0x20)), JOIN_CROSS_THICKNESS, lineCap: PenLineCap.Round);
            JoinCrossHotPen = new Pen(LabelBackground, JOIN_CROSS_THICKNESS, lineCap: PenLineCap.Round);
            SpeedBand = WithAlpha(Accent, SPEED_BAND_ALPHA);
            OnSpeedBand = owner.ResolveBrush(ON_ACCENT_BRUSH_KEY, Color.FromRgb(0x0B, 0x12, 0x20));
            DropPen = new Pen(Foreground, DROP_LINE);
        }

        /// <summary>The line where a part being moved will go.</summary>
        public Pen DropPen { get; }

        public Pen JoinCrossPen { get; }

        public IBrush SpeedBand { get; }

        public IBrush OnSpeedBand { get; }

        /// <summary>
        /// "» 4x faster" (with " · eased" for a ramp) or "« 0.5x slow motion", or just "4x" where that is too wide, or null
        /// where neither fits in <paramref name="room"/>.
        /// </summary>
        public FormattedText? SpeedLabel(SpeedRange speed, double room)
        {
            var key = speed with { Range = default };
            foreach (var isShort in (bool[])[false, true])
            {
                if (!_speedLabels.TryGetValue((key, isShort), out var label))
                {
                    var factor = SpeedRange.Label(speed.Factor);
                    var text = isShort ? factor
                        : string.Format(CultureInfo.CurrentCulture, speed.IsSlow ? SLOW_LABEL_FORMAT : SPEED_LABEL_FORMAT, factor) + (speed.Ramp ? RAMP_LABEL_SUFFIX : string.Empty);
                    label = MakeText(text, OnSpeedBand, FontWeight.Bold);
                    _speedLabels[(key, isShort)] = label;
                }

                if (label.Width <= room)
                {
                    return label;
                }
            }

            return null;
        }

        public Pen JoinCrossHotPen { get; }

        /// <summary>"Cut 2" for the second cut between kept parts, "Trimmed" for an end trimmed off (no number); made once each.</summary>
        public FormattedText CutLabel(int? number)
        {
            var key = number ?? 0;
            if (!_cutLabels.TryGetValue(key, out var label))
            {
                label = MakeText(number is { } cut ? string.Format(CultureInfo.CurrentCulture, CUT_LABEL_FORMAT, cut) : TRIMMED_LABEL, Muted);
                _cutLabels[key] = label;
            }

            return label;
        }

        public IBrush CutVeil { get; }

        public Pen KeptPen { get; }

        public Pen PlayheadHaloPen { get; }

        public Pen HeadHaloPen { get; }

        public Pen TileSeparatorPen { get; }

        public IBrush Track { get; }

        public IBrush Muted { get; }

        public IBrush Kept { get; }

        public IBrush Accent { get; }

        public IBrush Selection { get; }

        public IBrush Foreground { get; }

        public IBrush LabelBackground { get; }

        public Pen HatchPen { get; }

        public Pen TickPen { get; }

        public Pen HoverPen { get; }

        public Pen MarkPen { get; }

        public Pen SelectionPen { get; }

        public Pen GripPen { get; }

        public Pen PlayheadPen { get; }
    }

    /// <summary>The playhead's head and the two flags, built once at the origin and moved into place when drawn.</summary>
    private sealed class Shapes
    {
        public Geometry PlayheadHead { get; } = Triangle(new Point(-PLAYHEAD_HALF_WIDTH, 0), new Point(PLAYHEAD_HALF_WIDTH, 0), new Point(0, PLAYHEAD_HEAD_HEIGHT));

        /// <summary>A flag off the right of the mark's line, like the top of "[": the selection starts here.</summary>
        public Geometry InFlag { get; } = Triangle(new Point(0, 0), new Point(FLAG_WIDTH, 0), new Point(0, FLAG_HEIGHT));

        /// <summary>The mirror of <see cref="InFlag"/>, like the top of "]": the selection ends here.</summary>
        public Geometry OutFlag { get; } = Triangle(new Point(0, 0), new Point(-FLAG_WIDTH, 0), new Point(0, FLAG_HEIGHT));

        /// <summary>A split point's notch at the top of the track, pointing down into it.</summary>
        public Geometry NotchDown { get; } = Triangle(new Point(-SPLIT_NOTCH, 0), new Point(SPLIT_NOTCH, 0), new Point(0, SPLIT_NOTCH));

        /// <summary>The same notch at the bottom of the track, pointing up.</summary>
        public Geometry NotchUp { get; } = Triangle(new Point(-SPLIT_NOTCH, 0), new Point(SPLIT_NOTCH, 0), new Point(0, -SPLIT_NOTCH));

        private static StreamGeometry Triangle(Point a, Point b, Point c)
        {
            StreamGeometry triangle = new();
            using (var geometry = triangle.Open())
            {
                geometry.BeginFigure(a, true);
                geometry.LineTo(b);
                geometry.LineTo(c);
                geometry.EndFigure(true);
            }

            return triangle;
        }
    }
}
