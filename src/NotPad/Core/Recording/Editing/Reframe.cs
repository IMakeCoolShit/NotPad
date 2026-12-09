using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// "Fill the frame" for a shape narrower than the picture (a phone's 9:16): where across the picture the window should
/// sit at each moment. Where it has been aimed (<see cref="FrameAim"/>), it stays there for the rest of that part; aimed
/// again later in the part, it holds still until just before then and glides over, so it never drifts slowly across
/// what is between the two (a name at the edge, half in the frame for seconds); elsewhere it follows what the edit points at: a mark (an arrow or a box)
/// while it shows, and a close-up, which already fills the frame with what matters, in its middle; between them it
/// holds still. The path is smoothed, so the window glides rather than jumps, and its bends are rounded, so the
/// window's speed changes a little every frame rather than in a step every few. The editor's preview and a save both
/// work it out here, so they agree.
/// </summary>
internal static class Reframe
{
    /// <summary>How often the focus is looked at, and how long the window takes to glide to a new one.</summary>
    private const long STEP_MS = 100;
    private const long SMOOTH_MS = 1_200;

    /// <summary>
    /// How long the frame takes to move from one aim to the next, and how far ahead of the next it gets there: the
    /// smoothing spreads the move by half of <see cref="SMOOTH_MS"/> either side, so it is done as the next aim starts.
    /// </summary>
    private const long AIM_GLIDE_MS = 600;
    private const long AIM_ARRIVE_EARLY_MS = 600;

    /// <summary>
    /// A point that a straight line from its neighbours misses by less than this (a share of the width) is left out: on a
    /// phone well under a pixel, so an eased start or stop is kept as eased rather than cut into lurches.
    /// </summary>
    private const double TOLERANCE = 0.0001;

    /// <summary>
    /// How long each bend of the path is rounded over: the speed changes evenly through it, frame by frame, rather than
    /// all at once where a straight stretch meets the next (a stair-step every <see cref="STEP_MS"/>, three frames).
    /// </summary>
    private const long ROUND_MS = STEP_MS;

    /// <summary>
    /// How finely a stretch's speed is written (shares of the width a second): the speeds are chosen with this in mind,
    /// each landing its stretch's end where the track has it, so their rounding never adds up along a long edit.
    /// </summary>
    private const int SPEED_DECIMALS = 9;

    /// <summary>The middle, where the window starts with nothing to follow.</summary>
    private const double CENTRE = 0.5;

    /// <summary>Each track's path as bends, worked out once: the preview asks for the same track's places many times.</summary>
    private static readonly ConditionalWeakTable<IReadOnlyList<(long Ms, double X)>, GlidePath> _paths = [];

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
        List<double?> aimed = [];
        for (long at = 0; at <= length; at += STEP_MS)
        {
            seen.Add(FocusAt(edits, looks, at) is { } wanted ? Math.Clamp(wanted, lowest, 1 - lowest) : null);
            aimed.Add(looks.Aims.Count > 0 && AimedAt(edits, edits.ToSourceMs(at)) is { } aim ? Math.Clamp(aim, lowest, 1 - lowest) : null);
        }

        // Before the first thing to follow the window waits where that is; after, it holds the last. An aimed part goes
        // where it is aimed and leaves the parts around it as they would be without it.
        var held = seen.FirstOrDefault(value => value != null) ?? CENTRE;
        List<double> focus = [];
        for (var index = 0; index < seen.Count; index++)
        {
            held = seen[index] ?? held;
            focus.Add(aimed[index] ?? held);
        }

        // Averaged twice: once turns a jump into a steady slide, which starts and stops dead; twice eases it in and out.
        var reach = (int)(SMOOTH_MS / STEP_MS / 4);
        var smooth = Averaged(Averaged(focus, reach), reach);
        return Simplified([.. smooth.Select((x, index) => (index * STEP_MS, x))]);
    }

    /// <summary>
    /// The window's width as a share of the frame's when a <paramref name="canvas"/>-shaped video is filled from a
    /// <paramref name="frame"/>-sized picture at its full height; null when the shape is not narrower than the picture,
    /// so it is fitted inside instead.
    /// </summary>
    public static double? WindowShare((int Width, int Height) canvas, (int Width, int Height) frame) =>
        canvas.Width <= 0 || canvas.Height <= 0 || frame.Width <= 0 || frame.Height <= 0 || (long)frame.Width * canvas.Height <= (long)frame.Height * canvas.Width
            ? null
            : canvas.Width * frame.Height / (double)(canvas.Height * frame.Width);

    /// <summary>
    /// The window's middle at <paramref name="resultMs"/> on <paramref name="track"/>, as <see cref="Expression"/> has a
    /// save work it out: straight lines between the points with each bend rounded over <see cref="ROUND_MS"/>, the ends held.
    /// </summary>
    public static double ValueAt(IReadOnlyList<(long Ms, double X)> track, double resultMs)
    {
        var path = PathOf(track);
        var seconds = resultMs / 1_000;
        var x = path.Start;
        foreach (var bend in path.Bends)
        {
            x += bend.Change * Rounded(seconds - bend.From);
        }

        return x;
    }

    /// <summary>The window's left edge, as a share of the frame, for its middle at <paramref name="x"/>: kept inside the picture.</summary>
    public static double LeftOf(double x, double windowShare) => Math.Clamp(x - (windowShare / 2), 0, Math.Max(0, 1 - windowShare));

    /// <summary>
    /// Where the frame is aimed at <paramref name="sourceMs"/>: the aim before it in its part (the first, before any),
    /// held until just before the next one, then gliding (eased) to it; null in a part that has not been aimed.
    /// </summary>
    public static double? AimedAt(EditDecisionList edits, long sourceMs)
    {
        var part = edits.Segments.FirstOrDefault(segment => segment.Contains(sourceMs));
        if (part.LengthMs <= 0)
        {
            return null;
        }

        FrameAim? before = null;
        FrameAim? after = null;
        foreach (var aim in edits.Looks.Aims.Where(aim => part.Contains(aim.AtMs)))
        {
            if (aim.AtMs <= sourceMs)
            {
                before = aim;
            }
            else
            {
                after ??= aim;
            }
        }

        return (before, after) switch
        {
            (null, null) => null,
            (null, { } next) => next.X,
            ({ } last, null) => last.X,
            ({ } last, { } next) => last.X + ((next.X - last.X) * PictureLooks.Ease(Progress(edits, last.AtMs, next.AtMs, sourceMs))),
        };
    }

    /// <summary>
    /// How far the glide from the aim at <paramref name="fromMs"/> to the one at <paramref name="toMs"/> has got at
    /// <paramref name="sourceMs"/>, 0 to 1: none until <see cref="AIM_GLIDE_MS"/> before it is due, which is
    /// <see cref="AIM_ARRIVE_EARLY_MS"/> ahead of the next aim (or halfway, for two aims close together). Timed as the
    /// result plays, so a glide through a slowed or sped-up stretch keeps its pace rather than lurching where the speed changes.
    /// </summary>
    private static double Progress(EditDecisionList edits, long fromMs, long toMs, long sourceMs)
    {
        var (from, to, at) = (edits.ToResultMs(fromMs), edits.ToResultMs(toMs), edits.ToResultMs(sourceMs)) is ({ } resultFrom, { } resultTo, { } resultAt)
            ? (resultFrom, resultTo, resultAt)
            : (fromMs, toMs, sourceMs);
        var due = Math.Max(from + ((to - from) / 2), to - AIM_ARRIVE_EARLY_MS);
        var start = Math.Max(from, due - AIM_GLIDE_MS);
        return Math.Clamp((at - start) / (double)Math.Max(1, due - start), 0, 1);
    }

    /// <summary>The aim the frame follows at <paramref name="sourceMs"/>: the last at or before it in its part, else its part's first; null when none.</summary>
    public static FrameAim? AimInForce(EditDecisionList edits, long sourceMs)
    {
        var part = edits.Segments.FirstOrDefault(segment => segment.Contains(sourceMs));
        if (part.LengthMs <= 0)
        {
            return null;
        }

        var inPart = edits.Looks.Aims.Where(aim => part.Contains(aim.AtMs)).ToList();
        return inPart.LastOrDefault(aim => aim.AtMs <= sourceMs) ?? inPart.FirstOrDefault();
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

    /// <summary>
    /// An ffmpeg expression for <paramref name="track"/> at the time <paramref name="seconds"/> (an expression in seconds),
    /// as <see cref="ValueAt"/> works it out: the first place plus, for each bend, its change of speed times how far the
    /// time is past it, the bend rounded (a quadratic over <see cref="ROUND_MS"/>). The terms are added in pairs, pairs of
    /// pairs and so on, because ffmpeg refuses an expression nested deeper than about a hundred, and a long, busy edit has
    /// more bends than that.
    /// </summary>
    public static string Expression(IReadOnlyList<(long Ms, double X)> track, string seconds)
    {
        var path = PathOf(track);
        var round = Text(ROUND_MS / 1_000m);
        var twice = Text(2 * ROUND_MS / 1_000m);
        List<string> terms = [path.StartText];
        foreach (var bend in path.Bends)
        {
            terms.Add($"{bend.ChangeText}*(pow(clip({Since(seconds, bend.FromSeconds)},0,{round}),2)/{twice}+max({Since(seconds, bend.FromSeconds + (ROUND_MS / 1_000m))},0))");
        }

        StringBuilder expression = new();
        AppendSum(expression, terms, 0, terms.Count);
        return expression.ToString();
    }

    /// <summary>How far a rounded bend has got <paramref name="sinceSeconds"/> after it starts: a speed of one, eased in over <see cref="ROUND_MS"/>.</summary>
    private static double Rounded(double sinceSeconds)
    {
        var round = ROUND_MS / 1_000d;
        var easing = Math.Clamp(sinceSeconds, 0, round);
        return (easing * easing / (2 * round)) + Math.Max(sinceSeconds - round, 0);
    }

    /// <summary>The time <paramref name="seconds"/> less <paramref name="at"/>, written for ffmpeg.</summary>
    private static string Since(string seconds, decimal at) => at < 0 ? $"{seconds}+{Text(-at)}" : $"{seconds}-{Text(at)}";

    private static string Text(decimal value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>The path of <paramref name="track"/> as a start and bends: worked out once for each track.</summary>
    private static GlidePath PathOf(IReadOnlyList<(long Ms, double X)> track) => _paths.GetValue(track, Bent);

    /// <summary>
    /// <paramref name="track"/> as a start and the bends where its speed changes: each stretch's speed written to
    /// <see cref="SPEED_DECIMALS"/> places and chosen to land the stretch's end where the track has it, from wherever the
    /// written speeds before it have left the window.
    /// </summary>
    private static GlidePath Bent(IReadOnlyList<(long Ms, double X)> track)
    {
        if (track.Count == 0)
        {
            return new GlidePath((decimal)CENTRE, []);
        }

        var start = Math.Round((decimal)track[0].X, SPEED_DECIMALS);
        var place = start;
        var speed = 0m;
        List<(decimal At, decimal Change)> bends = [];
        for (var index = 0; index < track.Count - 1; index++)
        {
            var (fromMs, _) = track[index];
            var (toMs, toX) = track[index + 1];
            var span = Math.Max(1, toMs - fromMs) / 1_000m;
            var next = Math.Round(((decimal)toX - place) / span, SPEED_DECIMALS);
            place += next * span;
            if (next != speed)
            {
                bends.Add((fromMs / 1_000m, next - speed));
                speed = next;
            }
        }

        if (speed != 0)
        {
            bends.Add((track[^1].Ms / 1_000m, -speed));
        }

        return new GlidePath(start, [.. bends.Select(bend => (bend.At - (ROUND_MS / 2_000m), bend.Change))]);
    }

    /// <summary>Terms <paramref name="from"/> up to <paramref name="to"/> added as two halves, each added the same way.</summary>
    private static void AppendSum(StringBuilder expression, List<string> terms, int from, int to)
    {
        if (to - from == 1)
        {
            expression.Append(terms[from]);
            return;
        }

        var middle = (from + to) / 2;
        expression.Append('(');
        AppendSum(expression, terms, from, middle);
        expression.Append(")+(");
        AppendSum(expression, terms, middle, to);
        expression.Append(')');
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

    /// <summary>
    /// A track as ffmpeg and the preview both work it out: <see cref="Start"/>, then each bend's change of speed from its
    /// moment on (seconds, the start of its rounding), the numbers taken as written so both read the same.
    /// </summary>
    private sealed class GlidePath
    {
        public GlidePath(decimal start, IReadOnlyList<(decimal FromSeconds, decimal Change)> bends)
        {
            StartText = Text(start);
            Start = double.Parse(StartText, CultureInfo.InvariantCulture);
            Bends = [.. bends.Select(bend => new Bend(bend.FromSeconds, bend.Change))];
        }

        public string StartText { get; }

        public double Start { get; }

        public IReadOnlyList<Bend> Bends { get; }
    }

    /// <summary>One bend: from when its rounding starts, and by how much the speed changes.</summary>
    private sealed class Bend
    {
        public Bend(decimal fromSeconds, decimal change)
        {
            FromSeconds = fromSeconds;
            From = double.Parse(Text(fromSeconds), CultureInfo.InvariantCulture);
            ChangeText = Text(change);
            Change = double.Parse(ChangeText, CultureInfo.InvariantCulture);
        }

        public decimal FromSeconds { get; }

        public double From { get; }

        public string ChangeText { get; }

        public double Change { get; }
    }
}
