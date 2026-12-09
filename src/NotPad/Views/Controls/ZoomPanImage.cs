using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using NotPad.ViewModels;
using NotPad.Views.Controls.Annotations;

namespace NotPad.Views.Controls;

/// <summary>A picture that zooms about the pointer, pans by dragging, and takes marks when a tool is chosen.</summary>
/// <remarks>
/// The marks live in image pixels and are drawn under the same transform as the picture, so a drag at any zoom lands
/// where the pointer is and the saved file agrees with the screen. With no tool the left button pans; with a tool it
/// draws and the wheel pans. Escape in the window puts the tool down.
/// </remarks>
internal sealed class ZoomPanImage : Control
{
    private const double WHEEL_STEP = 1.15d;
    private const double MIN_DRAG_EXTENT = 3;
    private const double MIN_PEN_STEP = 1.5;
    private const double AUTO_THICKNESS_DIVISOR = 320;
    private const double MIN_AUTO_THICKNESS = 4;
    private const double AUTO_FONT_DIVISOR = 60;
    private const double MIN_AUTO_FONT_SIZE = 18;
    // Text on a screenshot is 20 to 40 pixels tall whatever the resolution, so the mosaic must
    // be at least that coarse or a card number stays readable through it.
    private const double REDACT_BLOCK_DIVISOR = 100;
    private const int MIN_REDACT_BLOCK = 20;

    public static readonly StyledProperty<IImage?> SourceProperty =
        AvaloniaProperty.Register<ZoomPanImage, IImage?>(nameof(Source));

    public static readonly StyledProperty<double> ZoomProperty =
        AvaloniaProperty.Register<ZoomPanImage, double>(
            nameof(Zoom), defaultValue: 1.0d, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> OffsetXProperty =
        AvaloniaProperty.Register<ZoomPanImage, double>(
            nameof(OffsetX), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> OffsetYProperty =
        AvaloniaProperty.Register<ZoomPanImage, double>(
            nameof(OffsetY), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<bool> IsFitToWindowProperty =
        AvaloniaProperty.Register<ZoomPanImage, bool>(
            nameof(IsFitToWindow), defaultValue: true, defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<double> FittedScaleProperty =
        AvaloniaProperty.Register<ZoomPanImage, double>(
            nameof(FittedScale), defaultValue: 1.0d, defaultBindingMode: BindingMode.OneWayToSource);

    public static readonly StyledProperty<AnnotationDocument?> AnnotationsProperty =
        AvaloniaProperty.Register<ZoomPanImage, AnnotationDocument?>(nameof(Annotations));

    public static readonly StyledProperty<AnnotationTool> ActiveToolProperty =
        AvaloniaProperty.Register<ZoomPanImage, AnnotationTool>(nameof(ActiveTool));

    public static readonly StyledProperty<Color> AnnotationColorProperty =
        AvaloniaProperty.Register<ZoomPanImage, Color>(nameof(AnnotationColor), defaultValue: Colors.Red);

    private static readonly Cursor _panCursor = StandardCursors.Get(StandardCursorType.SizeAll);
    private static readonly Cursor _drawCursor = StandardCursors.Get(StandardCursorType.Cross);

    private Point _dragOrigin;
    private bool _isPanning;
    private Annotation? _draft;
    private Point _draftStart;
    private AnnotationDocument? _subscribed;

    static ZoomPanImage()
    {
        AffectsRender<ZoomPanImage>(
            SourceProperty, ZoomProperty, OffsetXProperty, OffsetYProperty, IsFitToWindowProperty,
            AnnotationsProperty, ActiveToolProperty);
        FocusableProperty.OverrideDefaultValue<ZoomPanImage>(true);
    }

    /// <summary>The user clicked with the text tool; the point is in image pixels.</summary>
    public event EventHandler<Point>? TextRequested;

    public IImage? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public double Zoom
    {
        get => GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    public double OffsetX
    {
        get => GetValue(OffsetXProperty);
        set => SetValue(OffsetXProperty, value);
    }

    public double OffsetY
    {
        get => GetValue(OffsetYProperty);
        set => SetValue(OffsetYProperty, value);
    }

    public bool IsFitToWindow
    {
        get => GetValue(IsFitToWindowProperty);
        set => SetValue(IsFitToWindowProperty, value);
    }

    /// <summary>The scale fit mode shows the picture at, reported so the zoom buttons step from what is on screen.</summary>
    public double FittedScale
    {
        get => GetValue(FittedScaleProperty);
        set => SetValue(FittedScaleProperty, value);
    }

    public AnnotationDocument? Annotations
    {
        get => GetValue(AnnotationsProperty);
        set => SetValue(AnnotationsProperty, value);
    }

    public AnnotationTool ActiveTool
    {
        get => GetValue(ActiveToolProperty);
        set => SetValue(ActiveToolProperty, value);
    }

    public Color AnnotationColor
    {
        get => GetValue(AnnotationColorProperty);
        set => SetValue(AnnotationColorProperty, value);
    }

    /// <summary>Stroke width in image pixels: thick enough to read on a 4K screenshot, never silly on a small one.</summary>
    public double EffectiveThickness => Math.Max(MIN_AUTO_THICKNESS, Math.Round(LongestEdge() / AUTO_THICKNESS_DIVISOR));

    public double EffectiveFontSize => Math.Max(MIN_AUTO_FONT_SIZE, Math.Round(LongestEdge() / AUTO_FONT_DIVISOR));

    private int EffectiveBlockSize => Math.Max(MIN_REDACT_BLOCK, (int)Math.Round(LongestEdge() / REDACT_BLOCK_DIVISOR));

    public override void Render(DrawingContext context)
    {
        var source = Source;
        if (source == null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        var scale = EffectiveScale(source.Size);
        Size scaled = new(source.Size.Width * scale, source.Size.Height * scale);
        var origin = ComputeOrigin(scaled);

        context.DrawImage(source, new Rect(source.Size), new Rect(origin, scaled));

        var annotations = Annotations;
        var draft = _draft;
        if ((annotations == null || annotations.Items.Count == 0) && draft == null)
        {
            return;
        }

        var bitmap = source as WriteableBitmap;
        using (context.PushClip(new Rect(origin, scaled)))
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(origin.X, origin.Y)))
        {
            if (annotations != null)
            {
                foreach (var annotation in annotations.Items)
                {
                    AnnotationRenderer.Draw(context, annotation, bitmap);
                }
            }

            if (draft != null)
            {
                AnnotationRenderer.Draw(context, draft, bitmap);
            }
        }
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // The control fills whatever it is given. Measuring to the scaled image instead would make
        // a zoom change trigger a layout pass on the whole window, for no visual difference.
        var width = double.IsInfinity(availableSize.Width) ? Source?.Size.Width ?? 0 : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? Source?.Size.Height ?? 0 : availableSize.Height;
        return new Size(width, height);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == AnnotationsProperty)
        {
            if (_subscribed != null)
            {
                _subscribed.Changed -= OnAnnotationsChanged;
            }

            _subscribed = Annotations;
            if (_subscribed != null)
            {
                _subscribed.Changed += OnAnnotationsChanged;
            }
        }
        else if (change.Property == ActiveToolProperty)
        {
            _draft = null;
            Cursor = ActiveTool == AnnotationTool.None ? Cursor.Default : _drawCursor;
        }
        else if (change.Property == BoundsProperty || change.Property == SourceProperty)
        {
            FittedScale = FitScale(Source?.Size ?? default);
        }
    }

    private void OnAnnotationsChanged(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);

        var source = Source;
        if (source == null || e.Delta.Y == 0)
        {
            return;
        }

        // Plain wheel scrolls in most viewers; here there is nothing to scroll, so the wheel zooms
        // whether or not Ctrl is held, and Ctrl+wheel does the same thing for people who expect it.
        var factor = e.Delta.Y > 0 ? WHEEL_STEP : 1 / WHEEL_STEP;
        ZoomAbout(e.GetPosition(this), factor, source.Size);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);

        var source = Source;
        if (source == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        if (ActiveTool == AnnotationTool.None || Annotations == null)
        {
            _isPanning = true;
            _dragOrigin = e.GetPosition(this);
            e.Pointer.Capture(this);
            Cursor = _panCursor;
            return;
        }

        var point = ClampToImage(ToImage(e.GetPosition(this), source.Size), source.Size);

        if (ActiveTool == AnnotationTool.Text)
        {
            e.Handled = true;
            TextRequested?.Invoke(this, point);
            return;
        }

        _draftStart = point;
        _draft = BeginDraft(ActiveTool, point);
        e.Pointer.Capture(this);
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);

        if (_isPanning)
        {
            var position = e.GetPosition(this);
            var delta = position - _dragOrigin;
            _dragOrigin = position;

            // Panning implies a specific view, so fit mode ends here rather than silently ignoring
            // the drag and leaving the user pushing a picture that will not move. It ends at the
            // fitted scale, or the picture would jump to whatever the last manual zoom was.
            if (IsFitToWindow)
            {
                Zoom = FittedScale;
                IsFitToWindow = false;
            }

            OffsetX += delta.X;
            OffsetY += delta.Y;
            return;
        }

        var source = Source;
        if (_draft == null || source == null)
        {
            return;
        }

        var point = ClampToImage(ToImage(e.GetPosition(this), source.Size), source.Size);
        UpdateDraft(_draft, point);
        InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        EndPan(e.Pointer);
        CommitDraft(e.Pointer);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        EndPan(null);
        CommitDraft(null);
    }

    protected override void OnDoubleTapped(TappedEventArgs e)
    {
        base.OnDoubleTapped(e);

        if (ActiveTool != AnnotationTool.None)
        {
            return;
        }

        if (IsFitToWindow)
        {
            IsFitToWindow = false;
            Zoom = 1.0d;
        }
        else
        {
            IsFitToWindow = true;
        }

        OffsetX = 0;
        OffsetY = 0;
        e.Handled = true;
    }

    private Annotation BeginDraft(AnnotationTool tool, Point point)
    {
        var color = AnnotationColor;
        var thickness = EffectiveThickness;

        switch (tool)
        {
            case AnnotationTool.Arrow:
                return new ArrowAnnotation { Color = color, Thickness = thickness, Start = point, End = point };

            case AnnotationTool.Pen:
                PenAnnotation pen = new() { Color = color, Thickness = thickness };
                pen.Points.Add(point);
                return pen;

            case AnnotationTool.Redact:
                return new RedactAnnotation { Color = color, Thickness = thickness, Bounds = new Rect(point, new Size(0, 0)), BlockSize = EffectiveBlockSize };

            default:
                return new ShapeAnnotation { Kind = tool, Color = color, Thickness = thickness, Bounds = new Rect(point, new Size(0, 0)) };
        }
    }

    private void UpdateDraft(Annotation draft, Point point)
    {
        switch (draft)
        {
            case ArrowAnnotation arrow:
                arrow.End = point;
                break;

            case ShapeAnnotation shape:
                shape.Bounds = new Rect(_draftStart, point).Normalize();
                break;

            case RedactAnnotation redact:
                redact.Bounds = new Rect(_draftStart, point).Normalize();
                redact.Blocks = null;
                break;

            case PenAnnotation pen:
                var last = pen.Points[^1];
                if (Math.Abs(point.X - last.X) >= MIN_PEN_STEP || Math.Abs(point.Y - last.Y) >= MIN_PEN_STEP)
                {
                    pen.Points.Add(point);
                }

                break;

            default:
                break;
        }
    }

    private void CommitDraft(IPointer? pointer)
    {
        var draft = _draft;
        if (draft == null)
        {
            return;
        }

        _draft = null;
        pointer?.Capture(null);

        // A click that never became a drag is not a mark, except with the pen, where it is a dot.
        var keep = draft switch
        {
            ArrowAnnotation arrow => Math.Abs(arrow.End.X - arrow.Start.X) >= MIN_DRAG_EXTENT || Math.Abs(arrow.End.Y - arrow.Start.Y) >= MIN_DRAG_EXTENT,
            ShapeAnnotation shape => shape.Bounds.Width >= MIN_DRAG_EXTENT && shape.Bounds.Height >= MIN_DRAG_EXTENT,
            RedactAnnotation redact => redact.Bounds.Width >= MIN_DRAG_EXTENT && redact.Bounds.Height >= MIN_DRAG_EXTENT,
            _ => true
        };

        if (keep)
        {
            Annotations?.Add(draft);
        }

        InvalidateVisual();
    }

    private double LongestEdge()
    {
        var source = Source;
        return source == null ? 0 : Math.Max(source.Size.Width, source.Size.Height);
    }

    private Point ToImage(Point control, Size imageSize)
    {
        var scale = EffectiveScale(imageSize);
        var origin = ComputeOrigin(new Size(imageSize.Width * scale, imageSize.Height * scale));
        return new Point((control.X - origin.X) / scale, (control.Y - origin.Y) / scale);
    }

    private static Point ClampToImage(Point point, Size imageSize) =>
        new(Math.Clamp(point.X, 0, imageSize.Width), Math.Clamp(point.Y, 0, imageSize.Height));

    private double EffectiveScale(Size imageSize)
    {
        if (!IsFitToWindow)
        {
            return Math.Clamp(Zoom, ImageViewerViewModel.MIN_ZOOM, ImageViewerViewModel.MAX_ZOOM);
        }

        return FitScale(imageSize);
    }

    private double FitScale(Size imageSize)
    {
        if (imageSize.Width <= 0 || imageSize.Height <= 0)
        {
            return 1.0d;
        }

        var ratio = Math.Min(Bounds.Width / imageSize.Width, Bounds.Height / imageSize.Height);

        // Never above 1: a small image blown up to fill the window is a blur, not a better view.
        return Math.Min(ratio, 1.0d);
    }

    private Point ComputeOrigin(Size scaled) => new(
        ((Bounds.Width - scaled.Width) / 2) + OffsetX,
        ((Bounds.Height - scaled.Height) / 2) + OffsetY);

    private void ZoomAbout(Point cursor, double factor, Size imageSize)
    {
        var oldScale = EffectiveScale(imageSize);
        var newScale = Math.Clamp(oldScale * factor, ImageViewerViewModel.MIN_ZOOM, ImageViewerViewModel.MAX_ZOOM);

        if (Math.Abs(newScale - oldScale) < double.Epsilon)
        {
            return;
        }

        Size oldScaled = new(imageSize.Width * oldScale, imageSize.Height * oldScale);
        var oldOrigin = ComputeOrigin(oldScaled);

        // Where the cursor is, expressed in unscaled image pixels.
        var imageX = (cursor.X - oldOrigin.X) / oldScale;
        var imageY = (cursor.Y - oldOrigin.Y) / oldScale;

        IsFitToWindow = false;
        Zoom = newScale;

        Size newScaled = new(imageSize.Width * newScale, imageSize.Height * newScale);
        OffsetX = cursor.X - (imageX * newScale) - ((Bounds.Width - newScaled.Width) / 2);
        OffsetY = cursor.Y - (imageY * newScale) - ((Bounds.Height - newScaled.Height) / 2);
    }

    private void EndPan(IPointer? pointer)
    {
        if (!_isPanning)
        {
            return;
        }

        _isPanning = false;
        pointer?.Capture(null);
        Cursor = ActiveTool == AnnotationTool.None ? Cursor.Default : _drawCursor;
    }
}
