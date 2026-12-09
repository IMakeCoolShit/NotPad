using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using NotPad.Core.Recording.Editing.Sound;

namespace NotPad.Views.Controls;

/// <summary>
/// A small waveform for a sound's tile in the media panel, as CapCut's audio tiles show one: the sound's own when it is
/// known (the music in use), otherwise a drawn sketch of one, so a sound tile reads as sound at a glance.
/// </summary>
internal sealed class MiniWaveform : Control
{
    private const double BAR_WIDTH = 2;
    private const double BAR_GAP = 1.5;
    private const double MIN_BAR_SHARE = 0.08;
    private const double PADDING = 8;
    private const float MIN_NORMALISE_LEVEL = 0.02f;

    /// <summary>How tall each bar of the sketch is, as a share of the tile's height: a phrase rising and falling.</summary>
    private static readonly double[] _sketch = [0.2, 0.35, 0.55, 0.4, 0.7, 0.9, 0.65, 0.45, 0.8, 1, 0.75, 0.5, 0.3, 0.45, 0.6, 0.85, 0.7, 0.4, 0.25, 0.35, 0.5, 0.3, 0.2];

    public static readonly StyledProperty<AudioPeaks?> PeaksProperty =
        AvaloniaProperty.Register<MiniWaveform, AudioPeaks?>(nameof(Peaks));

    public static readonly StyledProperty<IBrush?> BrushProperty =
        AvaloniaProperty.Register<MiniWaveform, IBrush?>(nameof(Brush));

    static MiniWaveform() => AffectsRender<MiniWaveform>(PeaksProperty, BrushProperty);

    /// <summary>The sound drawn; null for the sketch.</summary>
    public AudioPeaks? Peaks
    {
        get => GetValue(PeaksProperty);
        set => SetValue(PeaksProperty, value);
    }

    /// <summary>The bars' colour.</summary>
    public IBrush? Brush
    {
        get => GetValue(BrushProperty);
        set => SetValue(BrushProperty, value);
    }

    /// <summary>How tall bar <paramref name="index"/> of <paramref name="count"/> is, 0 to 1: from the sound when known, else the sketch.</summary>
    internal static double BarShare(AudioPeaks? peaks, int index, int count)
    {
        if (peaks is not { BucketCount: > 0, DurationMs: > 0 } sound || count <= 0)
        {
            return _sketch[index % _sketch.Length];
        }

        var step = sound.DurationMs / (double)count;
        var (minimum, maximum) = sound.Between(index * step, (index + 1) * step);
        var level = Math.Max(Math.Abs(minimum), Math.Abs(maximum)) / Math.Max(MIN_NORMALISE_LEVEL, sound.Loudest);
        return Math.Clamp(level, MIN_BAR_SHARE, 1);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width - (2 * PADDING);
        var height = Bounds.Height - (2 * PADDING);
        if (width <= 0 || height <= 0 || Brush is not { } brush)
        {
            return;
        }

        var count = (int)(width / (BAR_WIDTH + BAR_GAP));
        var middle = Bounds.Height / 2;
        for (var bar = 0; bar < count; bar++)
        {
            var barHeight = Math.Max(BAR_WIDTH, BarShare(Peaks, bar, count) * height);
            context.FillRectangle(brush, new Rect(PADDING + (bar * (BAR_WIDTH + BAR_GAP)), middle - (barHeight / 2), BAR_WIDTH, barHeight), (float)(BAR_WIDTH / 2));
        }
    }
}
