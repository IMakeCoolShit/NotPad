using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;

namespace NotPad.Views.Controls;

/// <summary>
/// The editor's sound lane: the recording's waveform on the timeline's own scale, so a sound lines up with the moment
/// above it. Kept parts are drawn in the accent colour and cut parts faded, as on the timeline; the playhead runs
/// through it. With no waveform it says why (<see cref="StatusText"/>) instead.
/// </summary>
/// <remarks>
/// Every x comes from <see cref="EditTimeline.XAtMs"/>, so the lane must be laid out as wide as the timeline. The
/// waveform is one geometry per colour, rebuilt only when the size, the peaks or the kept parts change; a playhead move
/// redraws without rebuilding it. A quiet recording is scaled up to fill the lane, as its shape is what is read here.
/// </remarks>
internal sealed class WaveformLane : Control
{
    private const double LANE_CORNER = 4;
    private const double LANE_INSET = 3;
    private const double PLAYHEAD_THICKNESS = 2;
    private const double STATUS_FONT_SIZE = 11;

    /// <summary>Below this, the loudest sample is not scaled up: near-silence stays flat instead of becoming noise.</summary>
    private const float MIN_NORMALISE_LEVEL = 0.02f;

    private const string TRACK_BRUSH_KEY = "TileMediaBackgroundBrush";
    private const string FAINT_BRUSH_KEY = "FaintForegroundBrush";
    private const string MUTED_BRUSH_KEY = "MutedForegroundBrush";
    private const string ACCENT_BRUSH_KEY = "AccentForegroundBrush";
    private const string FOREGROUND_BRUSH_KEY = "ForegroundBrush";

    public static readonly StyledProperty<AudioPeaks?> PeaksProperty =
        AvaloniaProperty.Register<WaveformLane, AudioPeaks?>(nameof(Peaks));

    public static readonly StyledProperty<double> DurationMsProperty =
        AvaloniaProperty.Register<WaveformLane, double>(nameof(DurationMs));

    public static readonly StyledProperty<double> PositionMsProperty =
        AvaloniaProperty.Register<WaveformLane, double>(nameof(PositionMs));

    public static readonly StyledProperty<IReadOnlyList<TimeRange>?> KeptRangesProperty =
        AvaloniaProperty.Register<WaveformLane, IReadOnlyList<TimeRange>?>(nameof(KeptRanges));

    public static readonly StyledProperty<string?> StatusTextProperty =
        AvaloniaProperty.Register<WaveformLane, string?>(nameof(StatusText));

    private Palette? _palette;
    private (Geometry Kept, Geometry Cut)? _waveform;
    private (string Text, FormattedText Formatted)? _status;

    static WaveformLane()
    {
        AffectsRender<WaveformLane>(PeaksProperty, DurationMsProperty, PositionMsProperty, KeptRangesProperty, StatusTextProperty);
    }

    public WaveformLane()
    {
        ActualThemeVariantChanged += (_, _) =>
        {
            _palette = null;
            _status = null;
            InvalidateVisual();
        };
    }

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

        var waveform = _waveform ??= Build(peaks, width, lane, duration);
        context.DrawGeometry(null, palette.CutPen, waveform.Cut);
        context.DrawGeometry(null, palette.KeptPen, waveform.Kept);

        var x = EditTimeline.XAtMs(PositionMs, width, duration);
        context.DrawLine(palette.PlayheadPen, new Point(x, 0), new Point(x, height));
    }

    private (Geometry Kept, Geometry Cut) Build(AudioPeaks peaks, double width, Rect lane, double duration)
    {
        var kept = KeptRanges ?? [];
        var middle = lane.Center.Y;
        var halfHeight = Math.Max(1, (lane.Height / 2) - LANE_INSET);
        var loudest = peaks.Loudest;
        var gain = loudest >= MIN_NORMALISE_LEVEL ? 1 / loudest : 1;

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
                var startMs = EditTimeline.MsAtX(column, width, duration);
                var endMs = EditTimeline.MsAtX(column + 1, width, duration);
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

        public Pen KeptPen { get; } = new(owner.ResolveBrush(ACCENT_BRUSH_KEY, Color.FromRgb(0x5E, 0xA0, 0xFF)), 1);

        public Pen CutPen { get; } = new(owner.ResolveBrush(FAINT_BRUSH_KEY, Color.FromRgb(0x5C, 0x62, 0x70)), 1);

        public Pen PlayheadPen { get; } = new(owner.ResolveBrush(FOREGROUND_BRUSH_KEY, Colors.White), PLAYHEAD_THICKNESS);
    }
}
