using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;

namespace NotPad.Views.Controls;

/// <summary>A box on the picture, as fractions of the source picture, and which hidden area, mark, close-up or caption it is.</summary>
internal sealed class PictureAreaEventArgs(Guid? id, PictureRect area, ArrowTip tip = ArrowTip.BottomRight) : EventArgs
{
    public Guid? Id { get; } = id;

    public PictureRect Area { get; } = area;

    /// <summary>For a drawn arrow: the corner of <see cref="Area"/> the drag ended at, which it points to.</summary>
    public ArrowTip Tip { get; } = tip;
}

/// <summary>How far the picture has been dragged across while aiming a phone's or square's frame, as a share of its width (right is positive).</summary>
internal sealed class AimDragEventArgs(double share) : EventArgs
{
    public double Share { get; } = share;
}

/// <summary>
/// Lies over the editor's picture and makes its looks handleable with the mouse: a box dragged out to hide, a hidden
/// area clicked to select it and dragged to move or resize it, a caption clicked to select it, and in Crop mode the
/// crop's frame, its outside dimmed, dragged by its middle, edges or corners.
/// </summary>
/// <remarks>
/// <para>
/// The picture itself is drawn by the <see cref="Target"/> image (with the looks already on it); this draws only the
/// handles and outlines over it, at the image's own bounds. Everything is in fractions of the source picture, and
/// <see cref="Region"/> says which part of it the image shows (the crop, or all of it while cropping).
/// </para>
/// <para>
/// A drag changes nothing until it is let go: then one event says what it made, so each drag is one undo step.
/// </para>
/// </remarks>
internal sealed class PictureEditOverlay : Control
{
    /// <summary>How near a handle, in pixels, a press grabs it.</summary>
    internal const double HANDLE_REACH = 9;

    /// <summary>The moment read when the playhead is on a part cut away: no caption or effect shows there.</summary>
    private const long NOT_ON_TIMELINE_MS = -1;

    /// <summary>The smallest box a drag draws, in pixels; anything less is a click.</summary>
    internal const double MIN_DRAW_PIXELS = 6;

    private const double HANDLE_SIZE = 9;
    private const double OUTLINE = 2;
    private const double CROP_EDGE = 2;
    private const double CORNER_ARM = 14;
    private const double CORNER_THICKNESS = 4;
    private const byte DIM_ALPHA = 0x99;
    private const byte DRAFT_FILL_ALPHA = 0x33;
    private const byte THIRDS_ALPHA = 0x66;
    private const string ACCENT_BRUSH_KEY = "AccentForegroundBrush";
    private const double ARROW_WING = 14;
    private const double ARROW_WING_ANGLE = Math.PI / 7;

    private static readonly IImmutableSolidColorBrush _white = new ImmutableSolidColorBrush(Colors.White);
    private static readonly IImmutableSolidColorBrush _shadow = new ImmutableSolidColorBrush(Color.FromArgb(0xB0, 0, 0, 0));
    private static readonly IImmutableSolidColorBrush _dim = new ImmutableSolidColorBrush(Color.FromArgb(DIM_ALPHA, 0, 0, 0));
    private static readonly ImmutablePen _shadowPen = new(_shadow, OUTLINE + 2);
    private static readonly ImmutablePen _armPen = new(_shadow, 1);
    private static readonly ImmutablePen _dashedPen = new(_white, 1.5, new ImmutableDashStyle([4, 3], 0));
    private static readonly ImmutablePen _cropPen = new(_white, CROP_EDGE);
    private static readonly ImmutablePen _thirdsPen = new(new ImmutableSolidColorBrush(Color.FromArgb(THIRDS_ALPHA, 0xFF, 0xFF, 0xFF)), 1);

    /// <summary>The safe-area guides' dashed frame and a phone's covered edges: made once, not on every frame played.</summary>
    private static readonly ImmutablePen _safePen = new(
        new ImmutableSolidColorBrush(Color.FromArgb(SAFE_ALPHA, 0xFF, 0xFF, 0xFF)), 1, new ImmutableDashStyle([SAFE_DASH, SAFE_DASH], 0));
    private static readonly ImmutableSolidColorBrush _phoneCover = new(Color.FromArgb(PHONE_COVER_ALPHA, 0, 0, 0));

    public static readonly StyledProperty<Control?> TargetProperty =
        AvaloniaProperty.Register<PictureEditOverlay, Control?>(nameof(Target));

    public static readonly StyledProperty<PictureEditMode> ModeProperty =
        AvaloniaProperty.Register<PictureEditOverlay, PictureEditMode>(nameof(Mode));

    public static readonly StyledProperty<PictureRect> RegionProperty =
        AvaloniaProperty.Register<PictureEditOverlay, PictureRect>(nameof(Region), PictureRect.Whole);

    public static readonly StyledProperty<IReadOnlyList<HiddenArea>?> HiddenAreasProperty =
        AvaloniaProperty.Register<PictureEditOverlay, IReadOnlyList<HiddenArea>?>(nameof(HiddenAreas));

    public static readonly StyledProperty<IReadOnlyList<Caption>?> CaptionsProperty =
        AvaloniaProperty.Register<PictureEditOverlay, IReadOnlyList<Caption>?>(nameof(Captions));

    public static readonly StyledProperty<IReadOnlyList<PictureMark>?> MarksProperty =
        AvaloniaProperty.Register<PictureEditOverlay, IReadOnlyList<PictureMark>?>(nameof(Marks));

    public static readonly StyledProperty<IReadOnlyList<PictureZoom>?> ZoomsProperty =
        AvaloniaProperty.Register<PictureEditOverlay, IReadOnlyList<PictureZoom>?>(nameof(Zooms));

    public static readonly StyledProperty<Guid?> SelectedIdProperty =
        AvaloniaProperty.Register<PictureEditOverlay, Guid?>(nameof(SelectedId));

    public static readonly StyledProperty<PictureRect> CropRectProperty =
        AvaloniaProperty.Register<PictureEditOverlay, PictureRect>(nameof(CropRect), PictureRect.Whole);

    public static readonly StyledProperty<double?> CropRatioProperty =
        AvaloniaProperty.Register<PictureEditOverlay, double?>(nameof(CropRatio));

    public static readonly StyledProperty<double> PictureAspectProperty =
        AvaloniaProperty.Register<PictureEditOverlay, double>(nameof(PictureAspect), 16d / 9);

    public static readonly StyledProperty<double> PositionMsProperty =
        AvaloniaProperty.Register<PictureEditOverlay, double>(nameof(PositionMs));

    public static readonly StyledProperty<double> DurationMsProperty =
        AvaloniaProperty.Register<PictureEditOverlay, double>(nameof(DurationMs));

    public static readonly StyledProperty<bool> ShowSafeAreaProperty =
        AvaloniaProperty.Register<PictureEditOverlay, bool>(nameof(ShowSafeArea));

    public static readonly StyledProperty<bool> IsShapedProperty =
        AvaloniaProperty.Register<PictureEditOverlay, bool>(nameof(IsShaped));

    public static readonly StyledProperty<bool> CanAimProperty =
        AvaloniaProperty.Register<PictureEditOverlay, bool>(nameof(CanAim));

    public static readonly StyledProperty<bool> ShowPhoneSafeAreaProperty =
        AvaloniaProperty.Register<PictureEditOverlay, bool>(nameof(ShowPhoneSafeArea));

    public static readonly StyledProperty<PictureRect?> AimWindowProperty =
        AvaloniaProperty.Register<PictureEditOverlay, PictureRect?>(nameof(AimWindow));

    /// <summary>
    /// What a phone's own buttons and words cover on a tall video (Shorts, Reels, TikTok), as shares of the picture:
    /// a strip at the top, the right edge's buttons and the bottom's name and words.
    /// </summary>
    internal const double PHONE_SAFE_TOP = 0.08;
    internal const double PHONE_SAFE_RIGHT = 0.14;
    internal const double PHONE_SAFE_BOTTOM = 0.2;
    internal const double PHONE_SAFE_LEFT = 0.05;
    private const byte PHONE_COVER_ALPHA = 0x38;

    /// <summary>The share of the picture kept clear at each edge by the safe-area guide: words inside it are never cut off.</summary>
    internal const double SAFE_MARGIN = 0.05;
    private const double SAFE_DASH = 4;
    private const byte SAFE_ALPHA = 0x90;

    private readonly Cursor _drawCursor = StandardCursors.Get(StandardCursorType.Cross);
    private readonly Cursor _moveCursor = StandardCursors.Get(StandardCursorType.SizeAll);
    private readonly Cursor _pickCursor = StandardCursors.Get(StandardCursorType.Hand);
    private readonly Cursor _sideCursor = StandardCursors.Get(StandardCursorType.SizeWestEast);
    private readonly Cursor _upDownCursor = StandardCursors.Get(StandardCursorType.SizeNorthSouth);
    private readonly Cursor _diagonalCursor = StandardCursors.Get(StandardCursorType.TopLeftCorner);
    private readonly Cursor _otherDiagonalCursor = StandardCursors.Get(StandardCursorType.TopRightCorner);

    private Grip _grip;
    private Point _pressAt;
    private Point _lastAt;
    private PictureRect _pressRect;
    private PictureRect? _draft;
    private Guid? _dragId;
    private Guid? _hoverId;
    private bool _moved;
    private IBrush? _accent;
    private ImmutablePen? _accentPen;
    private ImmutableSolidColorBrush? _draftFill;
    private ImmutablePen? _draftArrowPen;

    static PictureEditOverlay()
    {
        AffectsRender<PictureEditOverlay>(
            ModeProperty, RegionProperty, HiddenAreasProperty, CaptionsProperty, MarksProperty, ZoomsProperty, SelectedIdProperty, CropRectProperty,
            PositionMsProperty, ShowSafeAreaProperty, IsShapedProperty, ShowPhoneSafeAreaProperty, AimWindowProperty);
    }

    public PictureEditOverlay()
    {
        // Everywhere over the picture answers the pointer, though only the handles and outlines are drawn.
        ActualThemeVariantChanged += (_, _) =>
        {
            _accent = null;
            _accentPen = null;
            _draftFill = null;
            _draftArrowPen = null;
            InvalidateVisual();
        };
    }

    /// <summary>A box was drawn in a drawing mode: the area to hide, mark or zoom in on (and, for an arrow, its tip).</summary>
    public event EventHandler<PictureAreaEventArgs>? AreaDrawn;

    /// <summary>A hidden area, mark or close-up was dragged to a new place or size and let go.</summary>
    public event EventHandler<PictureAreaEventArgs>? AreaMoved;

    /// <summary>A click on the picture: the hidden area or caption under it, or none (an empty part of the picture).</summary>
    public event EventHandler<PictureAreaEventArgs>? LookClicked;

    /// <summary>The crop's frame was dragged and let go in Crop mode.</summary>
    public event EventHandler<PictureAreaEventArgs>? CropChanged;

    /// <summary>The picture is being dragged across to aim a phone's or square's frame: how far, so far.</summary>
    public event EventHandler<AimDragEventArgs>? AimDragged;

    /// <summary>The aiming drag was let go.</summary>
    public event EventHandler? AimDropped;

    /// <summary>The aiming drag ended without being let go (the pointer was taken away): nothing should change.</summary>
    public event EventHandler? AimCancelled;

    /// <summary>A box that can be selected, moved and resized, whatever it is.</summary>
    private readonly record struct EditBox(Guid Id, PictureRect Area, TimeRange Shown, bool IsZoom);

    /// <summary>What a press has hold of.</summary>
    private enum Grip
    {
        None,
        Draw,
        Move,
        Aim,
        Left,
        Top,
        Right,
        Bottom,
        TopLeft,
        TopRight,
        BottomLeft,
        BottomRight,
    }

    /// <summary>
    /// True while the picture is shown in a phone's or square's shape: its looks are not where the source picture has
    /// them, so they are neither outlined nor picked here.
    /// </summary>
    public bool IsShaped
    {
        get => GetValue(IsShapedProperty);
        set => SetValue(IsShapedProperty, value);
    }

    /// <summary>True when a drag across the picture aims the shape's frame (<see cref="AimDragged"/>).</summary>
    public bool CanAim
    {
        get => GetValue(CanAimProperty);
        set => SetValue(CanAimProperty, value);
    }

    /// <summary>
    /// Where the phone's or square's frame lies on the picture (fractions of it) when the rest of the picture is shown
    /// round it: it is outlined there, and its safe area drawn inside it. Null when the picture is the frame itself.
    /// </summary>
    public PictureRect? AimWindow
    {
        get => GetValue(AimWindowProperty);
        set => SetValue(AimWindowProperty, value);
    }

    /// <summary>Shades what a phone's own buttons and words cover, so words can be kept clear of it.</summary>
    public bool ShowPhoneSafeArea
    {
        get => GetValue(ShowPhoneSafeAreaProperty);
        set => SetValue(ShowPhoneSafeAreaProperty, value);
    }

    /// <summary>Shows a dashed line inside the picture's edges while words are placed: keep them inside it and no screen cuts them off.</summary>
    public bool ShowSafeArea
    {
        get => GetValue(ShowSafeAreaProperty);
        set => SetValue(ShowSafeAreaProperty, value);
    }

    /// <summary>The picture this lies over: its bounds are where the picture is drawn.</summary>
    public Control? Target
    {
        get => GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    public PictureEditMode Mode
    {
        get => GetValue(ModeProperty);
        set => SetValue(ModeProperty, value);
    }

    /// <summary>The part of the source picture the image shows.</summary>
    public PictureRect Region
    {
        get => GetValue(RegionProperty);
        set => SetValue(RegionProperty, value);
    }

    public IReadOnlyList<HiddenArea>? HiddenAreas
    {
        get => GetValue(HiddenAreasProperty);
        set => SetValue(HiddenAreasProperty, value);
    }

    public IReadOnlyList<Caption>? Captions
    {
        get => GetValue(CaptionsProperty);
        set => SetValue(CaptionsProperty, value);
    }

    public IReadOnlyList<PictureMark>? Marks
    {
        get => GetValue(MarksProperty);
        set => SetValue(MarksProperty, value);
    }

    public IReadOnlyList<PictureZoom>? Zooms
    {
        get => GetValue(ZoomsProperty);
        set => SetValue(ZoomsProperty, value);
    }

    public Guid? SelectedId
    {
        get => GetValue(SelectedIdProperty);
        set => SetValue(SelectedIdProperty, value);
    }

    /// <summary>The crop's frame on the source picture, the whole of it without a crop.</summary>
    public PictureRect CropRect
    {
        get => GetValue(CropRectProperty);
        set => SetValue(CropRectProperty, value);
    }

    /// <summary>The crop's shape in pixels, width over height, kept while its frame is dragged; null for any shape.</summary>
    public double? CropRatio
    {
        get => GetValue(CropRatioProperty);
        set => SetValue(CropRatioProperty, value);
    }

    /// <summary>The source picture's width over its height.</summary>
    public double PictureAspect
    {
        get => GetValue(PictureAspectProperty);
        set => SetValue(PictureAspectProperty, value);
    }

    /// <summary>The playhead on the timeline (result time), or -1 on a part cut away: which hidden areas and captions are showing.</summary>
    public double PositionMs
    {
        get => GetValue(PositionMsProperty);
        set => SetValue(PositionMsProperty, value);
    }

    public double DurationMs
    {
        get => GetValue(DurationMsProperty);
        set => SetValue(DurationMsProperty, value);
    }

    /// <summary>Where the picture is drawn, in this control's coordinates; empty before it has a size.</summary>
    internal Rect PictureBounds
    {
        get
        {
            if (Target is not { } target || target.Bounds.Width <= 0 || target.Bounds.Height <= 0)
            {
                return default;
            }

            var origin = target.TranslatePoint(default, this) ?? target.Bounds.Position;
            return new Rect(origin, target.Bounds.Size);
        }
    }

    /// <summary>Where <paramref name="area"/> (source fractions) is drawn over a picture at <paramref name="bounds"/> showing <paramref name="region"/>.</summary>
    internal static Rect ToScreen(PictureRect area, Rect bounds, PictureRect region) =>
        new(
            bounds.X + ((area.X - region.X) / region.Width * bounds.Width),
            bounds.Y + ((area.Y - region.Y) / region.Height * bounds.Height),
            area.Width / region.Width * bounds.Width,
            area.Height / region.Height * bounds.Height);

    /// <summary>The source fractions under <paramref name="point"/>.</summary>
    internal static Point ToPicture(Point point, Rect bounds, PictureRect region) =>
        new(
            region.X + ((point.X - bounds.X) / bounds.Width * region.Width),
            region.Y + ((point.Y - bounds.Y) / bounds.Height * region.Height));

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TargetProperty)
        {
            if (change.OldValue is Control old)
            {
                old.PropertyChanged -= OnTargetChanged;
            }

            if (change.NewValue is Control target)
            {
                target.PropertyChanged += OnTargetChanged;
            }
        }
        else if (change.Property == ModeProperty)
        {
            CancelDrag();
            UpdateCursor(null);
        }
    }

    public override void Render(DrawingContext context)
    {
        // Hit-testable everywhere it lies, drawn nowhere it need not be.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var bounds = PictureBounds;
        if (bounds.Width <= 0)
        {
            return;
        }

        using (context.PushClip(bounds))
        {
            switch (Mode)
            {
                case PictureEditMode.Crop:
                    DrawCrop(context, bounds);
                    break;
                case PictureEditMode.Hide or PictureEditMode.Box or PictureEditMode.Zoom:
                    if (_draft is { } drawing)
                    {
                        var rect = ToScreen(Mode == PictureEditMode.Zoom ? FitZoom(drawing) : drawing, bounds, Region);
                        if (Mode != PictureEditMode.Box)
                        {
                            context.FillRectangle(DraftFill, rect);
                        }

                        DrawOutline(context, rect, selected: true);
                    }

                    break;
                case PictureEditMode.Arrow:
                    if (_grip == Grip.Draw && _moved)
                    {
                        DrawDraftArrow(context, _pressAt, _lastAt);
                    }

                    break;
                default:
                    if (IsShaped)
                    {
                        var frame = AimWindow is { } window
                            ? new Rect(bounds.X + (window.X * bounds.Width), bounds.Y, window.Width * bounds.Width, bounds.Height)
                            : bounds;
                        if (ShowPhoneSafeArea)
                        {
                            DrawPhoneSafeArea(context, frame);
                        }

                        if (AimWindow != null)
                        {
                            context.DrawRectangle(null, _shadowPen, frame);
                            context.DrawRectangle(null, new ImmutablePen(_white, OUTLINE), frame);
                        }

                        break;
                    }

                    if (ShowSafeArea)
                    {
                        DrawSafeArea(context, bounds);
                    }

                    DrawLooks(context, bounds);
                    break;
            }
        }
    }

    /// <summary>The safe-area guide: a faint dashed frame <see cref="SAFE_MARGIN"/> inside the picture's edges.</summary>
    private static void DrawSafeArea(DrawingContext context, Rect bounds)
    {
        var inset = Math.Min(bounds.Width, bounds.Height) * SAFE_MARGIN;
        var safe = bounds.Deflate(inset);
        context.DrawRectangle(null, _safePen, safe);
    }

    /// <summary>
    /// A phone's covered edges, faintly shaded, inside a dashed line: words kept within it are never under the app's
    /// buttons, name or description.
    /// </summary>
    private static void DrawPhoneSafeArea(DrawingContext context, Rect bounds)
    {
        var safe = new Rect(
            bounds.X + (bounds.Width * PHONE_SAFE_LEFT),
            bounds.Y + (bounds.Height * PHONE_SAFE_TOP),
            bounds.Width * (1 - PHONE_SAFE_LEFT - PHONE_SAFE_RIGHT),
            bounds.Height * (1 - PHONE_SAFE_TOP - PHONE_SAFE_BOTTOM));
        context.FillRectangle(_phoneCover, new Rect(bounds.X, bounds.Y, bounds.Width, safe.Y - bounds.Y));
        context.FillRectangle(_phoneCover, new Rect(bounds.X, safe.Bottom, bounds.Width, bounds.Bottom - safe.Bottom));
        context.FillRectangle(_phoneCover, new Rect(bounds.X, safe.Y, safe.X - bounds.X, safe.Height));
        context.FillRectangle(_phoneCover, new Rect(safe.Right, safe.Y, bounds.Right - safe.Right, safe.Height));
        context.DrawRectangle(null, _safePen, safe);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var point = e.GetCurrentPoint(this);
        var bounds = PictureBounds;
        if (!point.Properties.IsLeftButtonPressed || bounds.Width <= 0)
        {
            return;
        }

        _pressAt = point.Position;
        _moved = false;
        _draft = null;
        _dragId = null;
        switch (Mode)
        {
            case PictureEditMode.Hide or PictureEditMode.Arrow or PictureEditMode.Box or PictureEditMode.Zoom:
                if (bounds.Contains(point.Position))
                {
                    _grip = Grip.Draw;
                    e.Pointer.Capture(this);
                    e.Handled = true;
                }

                break;
            case PictureEditMode.Crop:
                _grip = GripAt(point.Position, ToScreen(CropRect, bounds, Region), bounds.Contains(point.Position));
                if (_grip == Grip.None && bounds.Contains(point.Position))
                {
                    // Outside the frame: a fresh frame is drawn from here.
                    _grip = Grip.Draw;
                }

                if (_grip != Grip.None)
                {
                    _pressRect = CropRect;
                    e.Pointer.Capture(this);
                    e.Handled = true;
                }

                break;
            default:
                if (IsShaped)
                {
                    if (CanAim && bounds.Contains(point.Position))
                    {
                        _grip = Grip.Aim;
                        e.Pointer.Capture(this);
                        e.Handled = true;
                    }

                    break;
                }

                PressOnLooks(e, point.Position, bounds);
                break;
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var position = e.GetPosition(this);
        var bounds = PictureBounds;
        if (_grip == Grip.None || bounds.Width <= 0)
        {
            Hover(position, bounds);
            return;
        }

        if (!_moved && Math.Abs(position.X - _pressAt.X) < 2 && Math.Abs(position.Y - _pressAt.Y) < 2)
        {
            return;
        }

        _moved = true;
        _lastAt = position;
        if (_grip == Grip.Aim)
        {
            AimDragged?.Invoke(this, new AimDragEventArgs((position.X - _pressAt.X) / bounds.Width));
            e.Handled = true;
            return;
        }

        var start = ToPicture(_pressAt, bounds, Region);
        var now = ToPicture(position, bounds, Region);
        _draft = _grip switch
        {
            Grip.Draw => PictureRect.FromCorners(start.X, start.Y, now.X, now.Y),
            Grip.Move => Move(_pressRect, now.X - start.X, now.Y - start.Y),
            _ => Resize(_pressRect, _grip, now, Mode == PictureEditMode.Crop ? FractionRatio() : IsZoom(_dragId) ? ZoomRatio() : null)
        };
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_grip == Grip.None)
        {
            return;
        }

        var grip = _grip;
        var draft = _draft;
        var id = _dragId;
        var moved = _moved;
        var tip = TipOf(_pressAt, _lastAt);
        var bounds = PictureBounds;
        CancelDrag();
        e.Pointer.Capture(null);
        e.Handled = true;
        if (grip == Grip.Aim)
        {
            if (moved)
            {
                AimDropped?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        if (!moved || draft is not { } area || bounds.Width <= 0)
        {
            return;
        }

        if (grip == Grip.Draw)
        {
            var screen = ToScreen(area, bounds, Region);
            if (screen.Width < MIN_DRAW_PIXELS || screen.Height < MIN_DRAW_PIXELS)
            {
                return;
            }

            if (Mode == PictureEditMode.Crop)
            {
                CropChanged?.Invoke(this, new PictureAreaEventArgs(null, CropRatio is > 0 ? area.FitRatio(CropRatio.Value, PictureAspect) : area));
            }
            else
            {
                AreaDrawn?.Invoke(this, new PictureAreaEventArgs(null, Mode == PictureEditMode.Zoom ? FitZoom(area) : area, tip));
            }

            return;
        }

        if (Mode == PictureEditMode.Crop)
        {
            CropChanged?.Invoke(this, new PictureAreaEventArgs(null, area));
        }
        else if (id != null)
        {
            AreaMoved?.Invoke(this, new PictureAreaEventArgs(id, area));
        }
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_grip == Grip.Aim)
        {
            AimCancelled?.Invoke(this, EventArgs.Empty);
        }

        CancelDrag();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_hoverId != null)
        {
            _hoverId = null;
            InvalidateVisual();
        }
    }

    /// <summary>The corner an arrow dragged from <paramref name="from"/> to <paramref name="to"/> points at.</summary>
    internal static ArrowTip TipOf(Point from, Point to) =>
        (to.X >= from.X, to.Y >= from.Y) switch
        {
            (true, true) => ArrowTip.BottomRight,
            (true, false) => ArrowTip.TopRight,
            (false, true) => ArrowTip.BottomLeft,
            _ => ArrowTip.TopLeft
        };

    /// <summary>Moves <paramref name="rect"/> by the given fractions, kept inside the picture.</summary>
    internal static PictureRect Move(PictureRect rect, double dx, double dy) =>
        new PictureRect(rect.X + dx, rect.Y + dy, rect.Width, rect.Height).Inside();

    /// <summary>
    /// <paramref name="rect"/> with the edge or corner <paramref name="grip"/> names dragged to <paramref name="to"/>; the
    /// opposite side stays put. With <paramref name="ratio"/> (width over height, in fractions) the shape is kept.
    /// </summary>
    private static PictureRect Resize(PictureRect rect, Grip grip, Point to, double? ratio)
    {
        var x = Math.Clamp(to.X, 0, 1);
        var y = Math.Clamp(to.Y, 0, 1);
        var left = grip is Grip.Left or Grip.TopLeft or Grip.BottomLeft ? Math.Min(x, rect.Right - PictureRect.MIN_SIDE) : rect.X;
        var right = grip is Grip.Right or Grip.TopRight or Grip.BottomRight ? Math.Max(x, rect.X + PictureRect.MIN_SIDE) : rect.Right;
        var top = grip is Grip.Top or Grip.TopLeft or Grip.TopRight ? Math.Min(y, rect.Bottom - PictureRect.MIN_SIDE) : rect.Y;
        var bottom = grip is Grip.Bottom or Grip.BottomLeft or Grip.BottomRight ? Math.Max(y, rect.Y + PictureRect.MIN_SIDE) : rect.Bottom;
        if (ratio is not { } shape || shape <= 0)
        {
            return new PictureRect(left, top, right - left, bottom - top).Inside();
        }

        // Keep the shape: the dragged side decides the size, the other follows, about the fixed side or the middle.
        var width = right - left;
        var height = bottom - top;
        if (grip is Grip.Top or Grip.Bottom)
        {
            width = height * shape;
        }
        else if (grip is Grip.Left or Grip.Right)
        {
            height = width / shape;
        }
        else if (width / height > shape)
        {
            height = width / shape;
        }
        else
        {
            width = height * shape;
        }

        // Too big for the picture: shrink, keeping the shape.
        var fit = Math.Min(1, Math.Min(1 / width, 1 / height));
        width *= fit;
        height *= fit;
        var newLeft = grip is Grip.Left or Grip.TopLeft or Grip.BottomLeft ? right - width
            : grip is Grip.Top or Grip.Bottom ? rect.X + ((rect.Width - width) / 2)
            : left;
        var newTop = grip is Grip.Top or Grip.TopLeft or Grip.TopRight ? bottom - height
            : grip is Grip.Left or Grip.Right ? rect.Y + ((rect.Height - height) / 2)
            : top;
        return new PictureRect(newLeft, newTop, width, height).Inside();
    }

    /// <summary>What a press at <paramref name="point"/> grabs of a box drawn at <paramref name="rect"/>.</summary>
    private static Grip GripAt(Point point, Rect rect, bool insidePicture)
    {
        var nearLeft = Math.Abs(point.X - rect.Left) <= HANDLE_REACH;
        var nearRight = Math.Abs(point.X - rect.Right) <= HANDLE_REACH;
        var nearTop = Math.Abs(point.Y - rect.Top) <= HANDLE_REACH;
        var nearBottom = Math.Abs(point.Y - rect.Bottom) <= HANDLE_REACH;
        var withinX = point.X >= rect.Left - HANDLE_REACH && point.X <= rect.Right + HANDLE_REACH;
        var withinY = point.Y >= rect.Top - HANDLE_REACH && point.Y <= rect.Bottom + HANDLE_REACH;
        return (nearLeft, nearRight, nearTop, nearBottom) switch
        {
            (true, _, true, _) => Grip.TopLeft,
            (_, true, true, _) => Grip.TopRight,
            (true, _, _, true) => Grip.BottomLeft,
            (_, true, _, true) => Grip.BottomRight,
            (true, _, _, _) when withinY => Grip.Left,
            (_, true, _, _) when withinY => Grip.Right,
            (_, _, true, _) when withinX => Grip.Top,
            (_, _, _, true) when withinX => Grip.Bottom,
            _ => insidePicture && rect.Contains(point) ? Grip.Move : Grip.None
        };
    }

    /// <summary>A press with no mode: a handle of the selected area, a showing area or caption, or nothing.</summary>
    private void PressOnLooks(PointerPressedEventArgs e, Point point, Rect bounds)
    {
        if (SelectedBox() is { } selected)
        {
            var grip = GripAt(point, ToScreen(selected.Area, bounds, Region), bounds.Contains(point));
            if (grip != Grip.None)
            {
                StartAreaDrag(e, selected, grip);
                return;
            }
        }

        // Zoomed in, the picture shows only the close-up: a click on it picks the close-up, to adjust on the whole picture.
        if (SelectedId == null && ZoomShowing() is { } zoom && bounds.Contains(point))
        {
            LookClicked?.Invoke(this, new PictureAreaEventArgs(zoom.Id, zoom.Area));
            e.Handled = true;
            return;
        }

        if (BoxAt(point, bounds) is { } area)
        {
            LookClicked?.Invoke(this, new PictureAreaEventArgs(area.Id, area.Area));
            StartAreaDrag(e, area, Grip.Move);
            return;
        }

        if (CaptionAt(point, bounds) is { } caption)
        {
            LookClicked?.Invoke(this, new PictureAreaEventArgs(caption.Id, default));
            e.Handled = true;
            return;
        }

        if (SelectedId != null && bounds.Contains(point))
        {
            LookClicked?.Invoke(this, new PictureAreaEventArgs(null, default));
            e.Handled = true;
        }
    }

    private void StartAreaDrag(PointerPressedEventArgs e, EditBox area, Grip grip)
    {
        _grip = grip;
        _dragId = area.Id;
        _pressRect = area.Area;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void Hover(Point point, Rect bounds)
    {
        if (bounds.Width <= 0)
        {
            return;
        }

        Grip grip = Grip.None;
        Guid? hover = null;
        switch (Mode)
        {
            case PictureEditMode.Hide or PictureEditMode.Arrow or PictureEditMode.Box or PictureEditMode.Zoom:
                Cursor = bounds.Contains(point) ? _drawCursor : null;
                return;
            case PictureEditMode.Crop:
                grip = GripAt(point, ToScreen(CropRect, bounds, Region), bounds.Contains(point));
                break;
            default:
                if (IsShaped)
                {
                    SetHover(null);
                    Cursor = CanAim && bounds.Contains(point) ? _sideCursor : null;
                    return;
                }

                if (SelectedBox() is { } selected)
                {
                    grip = GripAt(point, ToScreen(selected.Area, bounds, Region), bounds.Contains(point));
                }

                if (grip == Grip.None && SelectedId == null && ZoomShowing() != null && bounds.Contains(point))
                {
                    SetHover(null);
                    Cursor = _pickCursor;
                    return;
                }

                if (grip == Grip.None && BoxAt(point, bounds) is { } area)
                {
                    hover = area.Id;
                    grip = Grip.Move;
                }
                else if (grip == Grip.None && CaptionAt(point, bounds) is { } caption)
                {
                    hover = caption.Id;
                    Cursor = _pickCursor;
                    SetHover(hover);
                    return;
                }

                break;
        }

        SetHover(hover);
        UpdateCursor(grip);
    }

    private void SetHover(Guid? hover)
    {
        if (hover != _hoverId)
        {
            _hoverId = hover;
            InvalidateVisual();
        }
    }

    private void UpdateCursor(Grip? grip) =>
        Cursor = grip switch
        {
            Grip.Move => Mode == PictureEditMode.None && _hoverId != null && _hoverId != SelectedId ? _pickCursor : _moveCursor,
            Grip.Left or Grip.Right => _sideCursor,
            Grip.Top or Grip.Bottom => _upDownCursor,
            Grip.TopLeft or Grip.BottomRight => _diagonalCursor,
            Grip.TopRight or Grip.BottomLeft => _otherDiagonalCursor,
            _ => Mode is PictureEditMode.Hide or PictureEditMode.Arrow or PictureEditMode.Box or PictureEditMode.Zoom ? _drawCursor : null
        };

    private void CancelDrag()
    {
        var hadDraft = _draft != null;
        _grip = Grip.None;
        _draft = null;
        _dragId = null;
        _moved = false;
        if (hadDraft)
        {
            InvalidateVisual();
        }
    }

    private void OnTargetChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty)
        {
            InvalidateVisual();
        }
    }

    private long LookMs => PositionMs < 0 ? NOT_ON_TIMELINE_MS : (long)Math.Clamp(PositionMs, 0, Math.Max(0, DurationMs - 1));

    /// <summary>The boxes that can be selected, moved and resized: hidden areas, then marks (drawn over them), then close-ups.</summary>
    private IEnumerable<EditBox> Boxes() =>
        (HiddenAreas ?? []).Select(area => new EditBox(area.Id, area.Area, area.Shown, false))
            .Concat((Marks ?? []).Select(mark => new EditBox(mark.Id, mark.Area, mark.Shown, false)))
            .Concat((Zooms ?? []).Select(zoom => new EditBox(zoom.Id, zoom.Area, zoom.Shown, true)));

    private EditBox? SelectedBox()
    {
        foreach (var box in Boxes())
        {
            if (box.Id == SelectedId)
            {
                return box;
            }
        }

        return null;
    }

    /// <summary>The close-up the preview is zoomed into at the playhead, when nothing is selected.</summary>
    private PictureZoom? ZoomShowing() => Zooms?.FirstOrDefault(zoom => zoom.Shown.Contains(LookMs));

    private bool IsZoom(Guid? id) => id is { } zoomId && Zooms?.Any(zoom => zoom.Id == zoomId) == true;

    /// <summary>The topmost hidden area or mark showing at the playhead under <paramref name="point"/>; a close-up only once selected.</summary>
    private EditBox? BoxAt(Point point, Rect bounds)
    {
        var boxes = Boxes().ToList();
        for (var index = boxes.Count - 1; index >= 0; index--)
        {
            var box = boxes[index];
            var showing = box.IsZoom ? box.Id == SelectedId : box.Shown.Contains(LookMs) || box.Id == SelectedId;
            if (showing && ToScreen(box.Area, bounds, Region).Contains(point))
            {
                return box;
            }
        }

        return null;
    }

    /// <summary>The caption showing at the playhead whose box is under <paramref name="point"/>.</summary>
    private Caption? CaptionAt(Point point, Rect bounds)
    {
        if (Captions is not { } captions)
        {
            return null;
        }

        for (var index = captions.Count - 1; index >= 0; index--)
        {
            var caption = captions[index];
            if (caption.Shown.Contains(LookMs) && CaptionScreenRect(caption, bounds) is { } rect && rect.Contains(point))
            {
                return caption;
            }
        }

        return null;
    }

    /// <summary>Where a caption's box is drawn: laid out on the cropped picture, at the size the picture is shown.</summary>
    private Rect? CaptionScreenRect(Caption caption, Rect bounds)
    {
        // Captions sit on the crop's part of the picture, whichever part the image shows.
        var frame = Mode == PictureEditMode.Crop ? CropRect : Region;
        var frameOnScreen = ToScreen(frame, bounds, Region);
        if (PictureLooksPainter.CaptionArea(caption, (int)Math.Max(1, frameOnScreen.Width), (int)Math.Max(1, frameOnScreen.Height)) is not { } area)
        {
            return null;
        }

        return new Rect(
            frameOnScreen.X + (area.X * frameOnScreen.Width),
            frameOnScreen.Y + (area.Y * frameOnScreen.Height),
            area.Width * frameOnScreen.Width,
            area.Height * frameOnScreen.Height);
    }

    private void DrawLooks(DrawingContext context, Rect bounds)
    {
        foreach (var area in Boxes())
        {
            var selected = area.Id == SelectedId;
            var rect = ToScreen(selected && _draft is { } draft ? draft : area.Area, bounds, Region);
            if (selected)
            {
                DrawOutline(context, rect, selected: true);
                DrawHandles(context, rect);
            }
            else if (area.Id == _hoverId && area.Shown.Contains(LookMs) && !area.IsZoom)
            {
                DrawOutline(context, rect, selected: false);
            }
        }

        foreach (var caption in Captions ?? [])
        {
            if ((caption.Id == SelectedId || caption.Id == _hoverId) && caption.Shown.Contains(LookMs)
                && CaptionScreenRect(caption, bounds) is { } rect)
            {
                DrawOutline(context, rect.Inflate(3), caption.Id == SelectedId);
            }
        }
    }

    private void DrawCrop(DrawingContext context, Rect bounds)
    {
        var rect = ToScreen(_draft ?? CropRect, bounds, Region);

        // The part cut away, dimmed: above, below, left and right of the frame.
        context.FillRectangle(_dim, new Rect(bounds.X, bounds.Y, bounds.Width, Math.Max(0, rect.Top - bounds.Y)));
        context.FillRectangle(_dim, new Rect(bounds.X, rect.Bottom, bounds.Width, Math.Max(0, bounds.Bottom - rect.Bottom)));
        context.FillRectangle(_dim, new Rect(bounds.X, rect.Top, Math.Max(0, rect.Left - bounds.X), rect.Height));
        context.FillRectangle(_dim, new Rect(rect.Right, rect.Top, Math.Max(0, bounds.Right - rect.Right), rect.Height));

        for (var third = 1; third <= 2; third++)
        {
            var x = rect.Left + (rect.Width * third / 3);
            var y = rect.Top + (rect.Height * third / 3);
            context.DrawLine(_thirdsPen, new Point(x, rect.Top), new Point(x, rect.Bottom));
            context.DrawLine(_thirdsPen, new Point(rect.Left, y), new Point(rect.Right, y));
        }

        var inner = rect.Deflate(CROP_EDGE / 2);
        context.DrawRectangle(null, _shadowPen, inner);
        context.DrawRectangle(null, _cropPen, inner);

        // Thick corner arms, the way every photo app shows a crop: obviously something to grab.
        var arm = Math.Min(CORNER_ARM, Math.Min(rect.Width, rect.Height) / 3);
        foreach (var (cornerX, cornerY, dirX, dirY) in new[]
                 {
                     (rect.Left, rect.Top, 1, 1), (rect.Right, rect.Top, -1, 1), (rect.Left, rect.Bottom, 1, -1), (rect.Right, rect.Bottom, -1, -1)
                 })
        {
            var x = dirX > 0 ? cornerX : cornerX - CORNER_THICKNESS;
            var y = dirY > 0 ? cornerY : cornerY - CORNER_THICKNESS;
            context.DrawRectangle(_white, _armPen, new Rect(dirX > 0 ? cornerX : cornerX - arm, y, arm, CORNER_THICKNESS));
            context.DrawRectangle(_white, _armPen, new Rect(x, dirY > 0 ? cornerY : cornerY - arm, CORNER_THICKNESS, arm));
        }

        // The middle of each side, for dragging one side alone.
        foreach (var middle in new[] { new Point(rect.Center.X, rect.Top), new Point(rect.Center.X, rect.Bottom), new Point(rect.Left, rect.Center.Y), new Point(rect.Right, rect.Center.Y) })
        {
            var handle = new Rect(middle.X - (HANDLE_SIZE / 2), middle.Y - (HANDLE_SIZE / 2), HANDLE_SIZE, HANDLE_SIZE);
            context.DrawRectangle(_white, _armPen, handle);
        }
    }

    private void DrawOutline(DrawingContext context, Rect rect, bool selected)
    {
        context.DrawRectangle(null, _shadowPen, rect);
        context.DrawRectangle(null, selected ? AccentPen : _dashedPen, rect);
    }

    private void DrawHandles(DrawingContext context, Rect rect)
    {
        foreach (var point in new[]
                 {
                     rect.TopLeft, rect.TopRight, rect.BottomLeft, rect.BottomRight,
                     new Point(rect.Center.X, rect.Top), new Point(rect.Center.X, rect.Bottom), new Point(rect.Left, rect.Center.Y), new Point(rect.Right, rect.Center.Y)
                 })
        {
            var handle = new Rect(point.X - (HANDLE_SIZE / 2), point.Y - (HANDLE_SIZE / 2), HANDLE_SIZE, HANDLE_SIZE);
            context.DrawRectangle(_white, AccentPen, handle);
        }
    }

    /// <summary>An arrow from <paramref name="from"/> to <paramref name="to"/> while it is being drawn.</summary>
    private void DrawDraftArrow(DrawingContext context, Point from, Point to)
    {
        var pen = _draftArrowPen ??= new ImmutablePen(new ImmutableSolidColorBrush(AccentColor), OUTLINE + 1, lineCap: PenLineCap.Round);
        context.DrawLine(_shadowPen, from, to);
        context.DrawLine(pen, from, to);
        var angle = Math.Atan2(to.Y - from.Y, to.X - from.X);
        foreach (var side in (double[])[-1, 1])
        {
            var wing = angle + Math.PI + (side * ARROW_WING_ANGLE);
            context.DrawLine(pen, to, new Point(to.X + (ARROW_WING * Math.Cos(wing)), to.Y + (ARROW_WING * Math.Sin(wing))));
        }
    }

    /// <summary><paramref name="drawn"/> made the picture's shape, as the close-up it will be.</summary>
    private PictureRect FitZoom(PictureRect drawn) => PictureLooks.ZoomArea(drawn, CropRect.IsWhole ? null : CropRect);

    /// <summary>A close-up's shape in fractions of the source picture: that of the part shown, so it fills it.</summary>
    private double ZoomRatio() => Region.Height > 0 ? Region.Width / Region.Height : 1;

    /// <summary>The crop's kept shape as a width over height in fractions of the picture, or null for any shape.</summary>
    private double? FractionRatio() => CropRatio is > 0 && PictureAspect > 0 ? CropRatio.Value / PictureAspect : null;

    private Color AccentColor => (Accent as ISolidColorBrush)?.Color ?? Colors.DodgerBlue;

    private IBrush Accent =>
        _accent ??= this.TryFindResource(ACCENT_BRUSH_KEY, ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.DodgerBlue;

    private ImmutablePen AccentPen => _accentPen ??= new ImmutablePen(new ImmutableSolidColorBrush(AccentColor), OUTLINE);

    /// <summary>The faint accent inside a box being drawn, made once per theme.</summary>
    private ImmutableSolidColorBrush DraftFill => _draftFill ??= new ImmutableSolidColorBrush(AccentColor, DRAFT_FILL_ALPHA / 255d);
}
