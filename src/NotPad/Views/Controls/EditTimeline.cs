using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Media;
using NotPad.Core.Recording.Editing;

namespace NotPad.Views.Controls;

/// <summary>
/// The recording editor's timeline: the whole source as a track, the kept parts filled, the cut parts hatched, the
/// in/out marks, and a playhead that a click or drag moves.
/// </summary>
/// <remarks>
/// Everything is in source time, as in the editor's ViewModel, so a cut part stays where it was and reads as removed
/// rather than the track closing up under the pointer. Drawn by hand rather than built from a slider and rectangles:
/// one control keeps the marks, the ranges and the playhead on one scale with no layout pass between them.
/// </remarks>
internal sealed class EditTimeline : Control
{
    /// <summary>Space left and right of the track, so the playhead handle at either end is not clipped.</summary>
    internal const double TRACK_PADDING = 8;

    private const double MIN_HEIGHT = 44;
    private const double TRACK_TOP = 12;
    private const double TRACK_BOTTOM_GAP = 8;
    private const double TRACK_CORNER = 4;
    private const double HATCH_SPACING = 6;
    private const double MARK_THICKNESS = 2;
    private const double PLAYHEAD_THICKNESS = 2;
    private const double HANDLE_HALF_WIDTH = 5;
    private const double HANDLE_HEIGHT = 7;

    public static readonly StyledProperty<double> DurationMsProperty =
        AvaloniaProperty.Register<EditTimeline, double>(nameof(DurationMs));

    public static readonly StyledProperty<double> PositionMsProperty =
        AvaloniaProperty.Register<EditTimeline, double>(nameof(PositionMs), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<long?> InMsProperty =
        AvaloniaProperty.Register<EditTimeline, long?>(nameof(InMs));

    public static readonly StyledProperty<long?> OutMsProperty =
        AvaloniaProperty.Register<EditTimeline, long?>(nameof(OutMs));

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> KeptRangesProperty =
        AvaloniaProperty.Register<EditTimeline, IReadOnlyList<TimeRange>?>(nameof(KeptRanges));

    private bool _dragging;

    static EditTimeline()
    {
        AffectsRender<EditTimeline>(DurationMsProperty, PositionMsProperty, InMsProperty, OutMsProperty, KeptRangesProperty);
        MinHeightProperty.OverrideDefaultValue<EditTimeline>(MIN_HEIGHT);
    }

    /// <summary>Redraws in the new theme's colours, which are looked up at paint time.</summary>
    /// <remarks>The cursor is made here, not in the static constructor, which can run before the platform exists.</remarks>
    public EditTimeline()
    {
        Cursor = new Cursor(StandardCursorType.Hand);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    /// <summary>A press on the track: the playhead is about to follow the pointer.</summary>
    public event EventHandler? SeekStarted;

    /// <summary>The pointer was let go (or lost); the playhead has settled.</summary>
    public event EventHandler? SeekEnded;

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

    /// <summary>The source moment under <paramref name="x"/>, clamped to the recording.</summary>
    internal static double MsAtX(double x, double width, double durationMs)
    {
        var usable = width - (2 * TRACK_PADDING);
        if (usable <= 0 || durationMs <= 0)
        {
            return 0;
        }

        return Math.Clamp((x - TRACK_PADDING) / usable, 0, 1) * durationMs;
    }

    /// <summary>Where <paramref name="ms"/> is drawn, clamped to the track.</summary>
    internal static double XAtMs(double ms, double width, double durationMs)
    {
        var usable = Math.Max(0, width - (2 * TRACK_PADDING));
        if (durationMs <= 0)
        {
            return TRACK_PADDING;
        }

        return TRACK_PADDING + (Math.Clamp(ms / durationMs, 0, 1) * usable);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || DurationMs <= 0)
        {
            return;
        }

        _dragging = true;
        e.Pointer.Capture(this);
        SeekStarted?.Invoke(this, EventArgs.Empty);
        PositionMs = MsAtX(e.GetPosition(this).X, Bounds.Width, DurationMs);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragging)
        {
            PositionMs = MsAtX(e.GetPosition(this).X, Bounds.Width, DurationMs);
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
        {
            return;
        }

        PositionMs = MsAtX(e.GetPosition(this).X, Bounds.Width, DurationMs);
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
        var duration = DurationMs;
        var trackRect = new Rect(TRACK_PADDING, TRACK_TOP, Math.Max(0, width - (2 * TRACK_PADDING)), Math.Max(0, height - TRACK_TOP - TRACK_BOTTOM_GAP));
        if (trackRect.Width <= 0 || trackRect.Height <= 0)
        {
            return;
        }

        // The whole track is what was cut until a kept range is painted over it.
        context.DrawRectangle(ResolveBrush("TileMediaBackgroundBrush", Color.FromRgb(0x15, 0x17, 0x1B)), null, trackRect, TRACK_CORNER, TRACK_CORNER);
        DrawHatch(context, trackRect, new Pen(ResolveBrush("FaintForegroundBrush", Color.FromRgb(0x5C, 0x62, 0x70)), 1));

        if (duration <= 0)
        {
            return;
        }

        var keptFill = ResolveBrush("AccentTintStrongBrush", Color.FromRgb(0x1D, 0x33, 0x54));
        var accent = ResolveBrush("AccentForegroundBrush", Color.FromRgb(0x5E, 0xA0, 0xFF));
        foreach (var range in KeptRanges ?? [])
        {
            var left = XAtMs(range.StartMs, width, duration);
            var right = XAtMs(range.EndMs, width, duration);
            var rect = new Rect(left, trackRect.Top, Math.Max(1, right - left), trackRect.Height);
            context.DrawRectangle(keptFill, null, rect, TRACK_CORNER, TRACK_CORNER);
            context.DrawRectangle(accent, null, new Rect(rect.Left, rect.Bottom - 3, rect.Width, 3));
        }

        DrawSelection(context, trackRect, width, duration, accent);
        DrawPlayhead(context, width, height, duration);
    }

    private void EndDrag()
    {
        if (!_dragging)
        {
            return;
        }

        _dragging = false;
        SeekEnded?.Invoke(this, EventArgs.Empty);
    }

    private void DrawSelection(DrawingContext context, Rect trackRect, double width, double duration, IBrush accent)
    {
        var markPen = new Pen(accent, MARK_THICKNESS);
        if (InMs is { } inMs && OutMs is { } outMs && outMs > inMs)
        {
            var left = XAtMs(inMs, width, duration);
            var right = XAtMs(outMs, width, duration);
            context.DrawRectangle(ResolveBrush("AccentGlowBrush", Color.FromArgb(0x59, 0x5E, 0xA0, 0xFF)), null, new Rect(left, trackRect.Top, right - left, trackRect.Height));
        }

        foreach (var mark in new[] { InMs, OutMs })
        {
            if (mark is { } ms)
            {
                var x = XAtMs(ms, width, duration);
                context.DrawLine(markPen, new Point(x, trackRect.Top - 4), new Point(x, trackRect.Bottom + 4));
            }
        }
    }

    private void DrawPlayhead(DrawingContext context, double width, double height, double duration)
    {
        var brush = ResolveBrush("ForegroundBrush", Colors.White);
        var x = XAtMs(PositionMs, width, duration);
        context.DrawLine(new Pen(brush, PLAYHEAD_THICKNESS), new Point(x, 2), new Point(x, height - 2));

        var handle = new StreamGeometry();
        using (var geometry = handle.Open())
        {
            geometry.BeginFigure(new Point(x - HANDLE_HALF_WIDTH, 0), true);
            geometry.LineTo(new Point(x + HANDLE_HALF_WIDTH, 0));
            geometry.LineTo(new Point(x, HANDLE_HEIGHT));
            geometry.EndFigure(true);
        }

        context.DrawGeometry(brush, null, handle);
    }

    private static void DrawHatch(DrawingContext context, Rect rect, Pen pen)
    {
        using (context.PushClip(rect))
        {
            for (var x = rect.Left - rect.Height; x < rect.Right; x += HATCH_SPACING)
            {
                context.DrawLine(pen, new Point(x, rect.Bottom), new Point(x + rect.Height, rect.Top));
            }
        }
    }

    private IBrush ResolveBrush(string key, Color fallback)
    {
        // The plain TryFindResource(key) is not theme-aware and always returns the Dark entry.
        if (this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}
