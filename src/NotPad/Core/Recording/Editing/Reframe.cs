using System.Globalization;
using System.Text;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// "Fill the frame" for a shape narrower than the picture (a phone's 9:16): where across the picture the window should
/// sit at each moment, following what the edit points at. A mark (an arrow or a box) is followed while it shows; a
/// close-up already fills the frame with what matters, so the window centres on it; between them it holds still. The
/// path is smoothed, so the window glides rather than jumps.
/// </summary>
internal static class Reframe
{
    /// <summary>How often the focus is looked at, and how long the window takes to glide to a new one.</summary>
    private const long STEP_MS = 100;
    private const long SMOOTH_MS = 1_200;

    /// <summary>A point that a straight line from its neighbours misses by less than this (a share of the width) is left out.</summary>
    private const double TOLERANCE = 0.004;

    /// <summary>The middle, where the window starts with nothing to follow.</summary>
    private const double CENTRE = 0.5;

    /// <summary>
    /// The window's middle over the result, as moments (result milliseconds) and shares of the frame's width (the
    /// picture as cropped, after any close-up): straight lines between them.
    /// </summary>
    /// <param name="windowShare">
    /// The window's width as a share of the frame's: a focus nearer the edge than half of it is taken as the nearest place
    /// the window can reach, before smoothing, so a glide to the edge eases to a stop rather than hitting the edge.
    /// </param>
    public static IReadOnlyList<(long Ms, double X)> FocusTrack(EditDecisionList edits, double windowShare = 0)
    {
        var lowest = Math.Clamp(windowShare / 2, 0, CENTRE);
        var looks = edits.Looks;
        var length = Math.Max(0, edits.ResultDurationMs);
        List<double?> seen = [];
        for (long at = 0; at <= length; at += STEP_MS)
        {
            seen.Add(FocusAt(edits, looks, at) is { } wanted ? Math.Clamp(wanted, lowest, 1 - lowest) : null);
        }

        // Before the first thing to follow the window waits where that is; after, it holds the last.
        var held = seen.FirstOrDefault(value => value != null) ?? CENTRE;
        List<double> focus = [];
        foreach (var value in seen)
        {
            held = value ?? held;
            focus.Add(held);
        }

        // Averaged twice: once turns a jump into a steady slide, which starts and stops dead; twice eases it in and out.
        var reach = (int)(SMOOTH_MS / STEP_MS / 4);
        var smooth = Averaged(Averaged(focus, reach), reach);
        return Simplified([.. smooth.Select((x, index) => (index * STEP_MS, x))]);
    }

    /// <summary>Each value as the mean of those within <paramref name="reach"/> steps of it.</summary>
    private static List<double> Averaged(List<double> values, int reach)
    {
        List<double> averaged = [];
        for (var index = 0; index < values.Count; index++)
        {
            var from = Math.Max(0, index - reach);
            var to = Math.Min(values.Count - 1, index + reach);
            averaged.Add(values.Skip(from).Take(to - from + 1).Average());
        }

        return averaged;
    }

    /// <summary>An ffmpeg expression for <paramref name="track"/> at the time <paramref name="seconds"/> (an expression in seconds).</summary>
    public static string Expression(IReadOnlyList<(long Ms, double X)> track, string seconds)
    {
        if (track.Count == 0)
        {
            return CENTRE.ToString(CultureInfo.InvariantCulture);
        }

        StringBuilder expression = new();
        var closing = 0;
        for (var index = 0; index < track.Count - 1; index++)
        {
            var (fromMs, fromX) = track[index];
            var (toMs, toX) = track[index + 1];
            var start = FfmpegProcess.Seconds(fromMs);
            var span = Math.Max(1, toMs - fromMs) / 1_000d;
            expression.Append(CultureInfo.InvariantCulture, $"if(lt({seconds},{FfmpegProcess.Seconds(toMs)}),{fromX:0.####}+{toX - fromX:0.####}*clip(({seconds}-{start})/{span:0.###},0,1),");
            closing++;
        }

        expression.Append(track[^1].X.ToString("0.####", CultureInfo.InvariantCulture)).Append(')', closing);
        return expression.ToString();
    }

    /// <summary>Where to look at <paramref name="resultMs"/>: the marks showing, as the close-up under way shows them; null for nothing in particular.</summary>
    private static double? FocusAt(EditDecisionList edits, PictureLooks looks, long resultMs)
    {
        var sourceMs = edits.ToSourceMs(resultMs);
        var window = looks.ZoomWindowAt(resultMs, edits);
        var region = looks.Crop ?? PictureRect.Whole;
        var marks = looks.MarksAt(sourceMs).ToList();
        if (marks.Count > 0)
        {
            var middle = marks.Average(mark => (mark.Area.X + (mark.Area.Width / 2) - region.X) / region.Width);
            return window is { } shown ? Math.Clamp((middle - shown.X) / shown.Width, 0, 1) : Math.Clamp(middle, 0, 1);
        }

        return window != null ? CENTRE : null;
    }

    /// <summary>Only the points where the path bends: a straight stretch keeps its two ends.</summary>
    private static List<(long Ms, double X)> Simplified(List<(long Ms, double X)> points)
    {
        if (points.Count <= 2)
        {
            return points;
        }

        List<(long Ms, double X)> kept = [points[0]];
        for (var index = 1; index < points.Count - 1; index++)
        {
            var (fromMs, fromX) = kept[^1];
            var (toMs, toX) = points[index + 1];
            var (atMs, atX) = points[index];
            var expected = fromX + ((toX - fromX) * (atMs - fromMs) / Math.Max(1, toMs - fromMs));
            if (Math.Abs(expected - atX) > TOLERANCE)
            {
                kept.Add(points[index]);
            }
        }

        kept.Add(points[^1]);
        return kept;
    }
}
