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
/// The music's own lane under the sound lane, on the same time scale: the music's waveform as it plays under each
/// moment of the recording, looping where the music is shorter, its height following the music's volume and fades.
/// </summary>
/// <remarks>
/// The music runs in result time, so a cut part has no music under it (drawn as a gap) and the music carries on
/// across the cut. A click or drag moves the playhead, as on the other lanes; the thin line across the lane is the
/// music's volume, and dragging it up or down sets it.
/// </remarks>
internal sealed class MusicLane : Control
{
    private const double LANE_CORNER = 4;
    private const double LANE_INSET = 3;
    private const double PLAYHEAD_THICKNESS = 2;
    private const double LABEL_FONT_SIZE = 10.5;
    private const double LABEL_LEFT = 6;
    private const double LABEL_TOP = 2;
    private const float MIN_NORMALISE_LEVEL = 0.02f;
    private const byte WAVE_ALPHA = 0xC0;
    private const double NO_PEAKS_LEVEL = 0.5;
    private const string TRACK_BRUSH_KEY = "TileMediaBackgroundBrush";
    private const string ACCENT_BRUSH_KEY = "AccentForegroundBrush";
    private const string FOREGROUND_BRUSH_KEY = "ForegroundBrush";
    private const string LABEL_FORMAT = "♪ {0}";
    private const double LINE_REACH = 5;
    private const double LINE_THICKNESS = 1.5;
    private const double PERCENT = 100;

    /// <summary>The music's colour: a green apart from the sound lane's blue, so the two never read as one.</summary>
    private static readonly Color _musicColor = Color.FromRgb(0x3C, 0xC8, 0x8C);

    public static readonly StyledProperty<AudioPeaks?> PeaksProperty =
        AvaloniaProperty.Register<MusicLane, AudioPeaks?>(nameof(Peaks));

    public static readonly StyledProperty<EditDecisionList?> EditsProperty =
        AvaloniaProperty.Register<MusicLane, EditDecisionList?>(nameof(Edits));

    public static readonly StyledProperty<double> DurationMsProperty =
        AvaloniaProperty.Register<MusicLane, double>(nameof(DurationMs));

    public static readonly StyledProperty<double> PositionMsProperty =
        AvaloniaProperty.Register<MusicLane, double>(nameof(PositionMs), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<TimelineViewport?> ViewportProperty =
        AvaloniaProperty.Register<MusicLane, TimelineViewport?>(nameof(Viewport));

    public static readonly StyledProperty<double> VolumePercentProperty =
        AvaloniaProperty.Register<MusicLane, double>(nameof(VolumePercent), defaultBindingMode: BindingMode.TwoWay);

    private bool _dragging;
    private bool _draggingVolume;

    static MusicLane()
    {
        AffectsRender<MusicLane>(PeaksProperty, EditsProperty, DurationMsProperty, PositionMsProperty, ViewportProperty, VolumePercentProperty);
    }

    public MusicLane()
    {
        // The lane's colours come from the theme: a switch to dark or light draws it again in the new ones.
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }
    /// <summary>The music file's waveform, or null while it is read.</summary>
    public AudioPeaks? Peaks
    {
        get => GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    public EditDecisionList? Edits
    {
        get => GetValue(EditsProperty);
        set => SetValue(EditsProperty, value);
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

    public TimelineViewport? Viewport
    {
        get => GetValue(ViewportProperty);
        set => SetValue(ViewportProperty, value);
    }

    /// <summary>The music's volume as a percentage, its line across the lane; dragging the line sets it.</summary>
    public double VolumePercent
    {
        get => GetValue(VolumePercentProperty);
        set => SetValue(VolumePercentProperty, value);
    }

    /// <summary>How far down the lane the volume line sits: the top is the loudest the music goes, the bottom silence.</summary>
    internal double VolumeLineY => Bounds.Height * (1 - Math.Clamp(VolumePercent / (BackgroundMusic.MAX_VOLUME * PERCENT), 0, 1));

    /// <summary>The volume a drag to <paramref name="y"/> sets, as a whole percentage.</summary>
    internal double VolumePercentAt(double y) =>
        Bounds.Height <= 0 ? VolumePercent : Math.Round(Math.Clamp(1 - (y / Bounds.Height), 0, 1) * BackgroundMusic.MAX_VOLUME * PERCENT);

    /// <summary>The pixel columns that drew music in the last render; for tests.</summary>
    internal int DrawnColumns { get; private set; }

    /// <summary>
    /// How loud the music is under <paramref name="sourceMs"/> and which moment of the music plays there, or null where
    /// no music plays (a cut part, or no music).
    /// </summary>
    internal static (double MusicMs, double Gain)? MusicUnder(EditDecisionList edits, double sourceMs)
    {
        if (edits.Music is not { } music || edits.ToResultMs((long)sourceMs) is not { } resultMs)
        {
            return null;
        }

        return (music.MusicMsAt(resultMs), music.GainAt(resultMs, edits.ResultDurationMs));
    }

    public override void Render(DrawingContext context)
    {
        var width = Bounds.Width;
        var lane = new Rect(0, 0, width, Bounds.Height);
        context.DrawRectangle(this.ResolveBrush(TRACK_BRUSH_KEY, Color.FromRgb(0x15, 0x17, 0x1B)), null, lane, LANE_CORNER, LANE_CORNER);
        DrawnColumns = 0;
        if (Edits is not { Music: { } music } edits || width <= 0 || DurationMs <= 0)
        {
            return;
        }

        var (shownStartMs, shownLengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);
        var middle = lane.Center.Y;
        var halfHeight = Math.Max(1, (lane.Height / 2) - LANE_INSET);
        var peaks = Peaks;
        var normalise = peaks != null && peaks.Loudest >= MIN_NORMALISE_LEVEL ? 1 / peaks.Loudest : 1;
        var wave = new SolidColorBrush(Color.FromArgb(WAVE_ALPHA, _musicColor.R, _musicColor.G, _musicColor.B));
        StreamGeometry geometry = new();
        using (var shape = geometry.Open())
        {
            for (var column = 0; column < (int)Math.Ceiling(width); column++)
            {
                var startMs = EditTimeline.MsAtX(column, width, shownStartMs, shownLengthMs);
                var endMs = EditTimeline.MsAtX(column + 1, width, shownStartMs, shownLengthMs);
                if (MusicUnder(edits, (startMs + endMs) / 2) is not { } under)
                {
                    continue;
                }

                // Without the waveform yet, a steady band at the music's level still shows where it plays.
                var level = peaks == null
                    ? NO_PEAKS_LEVEL
                    : Math.Min(1, Math.Max(Math.Abs(peaks.Between(under.MusicMs, under.MusicMs + Math.Max(1, endMs - startMs)).Maximum), MIN_NORMALISE_LEVEL) * normalise);
                var height = Math.Max(1, level * (under.Gain / BackgroundMusic.MAX_VOLUME) * halfHeight * 2);
                shape.BeginFigure(new Point(column, middle - (height / 2)), isFilled: true);
                shape.LineTo(new Point(column + 1, middle - (height / 2)));
                shape.LineTo(new Point(column + 1, middle + (height / 2)));
                shape.LineTo(new Point(column, middle + (height / 2)));
                shape.EndFigure(isClosed: true);
                DrawnColumns++;
            }
        }

        context.DrawGeometry(wave, null, geometry);

        var label = new FormattedText(
            string.Format(CultureInfo.CurrentCulture, LABEL_FORMAT, music.Name),
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            Typeface.Default,
            LABEL_FONT_SIZE,
            this.ResolveBrush(FOREGROUND_BRUSH_KEY, Colors.White));
        // A lane folded to a slim strip has no room for its name.
        if (label.Height + LABEL_TOP <= Bounds.Height)
        {
            context.DrawText(label, new Point(LABEL_LEFT, LABEL_TOP));
        }

        var lineY = VolumeLineY;
        context.DrawLine(new Pen(new SolidColorBrush(_musicColor), LINE_THICKNESS), new Point(0, lineY), new Point(width, lineY));

        var playheadX = EditTimeline.XAtMs(PositionMs, width, shownStartMs, shownLengthMs);
        if (playheadX >= 0 && playheadX <= width)
        {
            context.DrawRectangle(
                this.ResolveBrush(ACCENT_BRUSH_KEY, Color.FromRgb(0x5E, 0xA0, 0xFF)),
                null,
                new Rect(playheadX - (PLAYHEAD_THICKNESS / 2), 0, PLAYHEAD_THICKNESS, lane.Height));
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        var point = e.GetPosition(this);
        _draggingVolume = Edits?.Music != null && Math.Abs(point.Y - VolumeLineY) <= LINE_REACH;
        _dragging = !_draggingVolume;
        e.Pointer.Capture(this);
        if (_draggingVolume)
        {
            VolumePercent = VolumePercentAt(point.Y);
        }
        else
        {
            SeekTo(point.X);
        }

        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var point = e.GetPosition(this);
        if (_draggingVolume)
        {
            VolumePercent = VolumePercentAt(point.Y);
        }
        else if (_dragging)
        {
            SeekTo(point.X);
        }
        else
        {
            Cursor = Edits?.Music != null && Math.Abs(point.Y - VolumeLineY) <= LINE_REACH ? new Cursor(StandardCursorType.SizeNorthSouth) : null;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _dragging = false;
        _draggingVolume = false;
        e.Pointer.Capture(null);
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

            if (change.NewValue is TimelineViewport viewport)
            {
                viewport.Changed += OnViewportChanged;
            }
        }
    }

    private void OnViewportChanged(object? sender, EventArgs e) => InvalidateVisual();

    private void SeekTo(double x)
    {
        var (startMs, lengthMs) = EditTimeline.ShownPart(Viewport, DurationMs);
        PositionMs = Math.Clamp(EditTimeline.MsAtX(x, Bounds.Width, startMs, lengthMs), 0, DurationMs);
    }
}
