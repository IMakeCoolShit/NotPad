using Avalonia;
using Avalonia.Input;
using Avalonia.Media;

namespace NotPad.Views.Controls;

/// <summary>
/// Snapping while dragging on the lanes: a moment dragged near the playhead, a part or clip edge, a mark, a caption or a
/// voice-over's edge jumps onto it, so things line up without fiddling. Holding Alt lets go of every snap.
/// </summary>
internal static class TimelineSnap
{
    /// <summary>How near, in pixels, a dragged moment has to come to a snap point to land on it.</summary>
    public const double REACH_PIXELS = 8;

    /// <summary>The snap line's dashes and width.</summary>
    private const double LINE_THICKNESS = 1.5;
    private const double DASH = 3;

    /// <summary>The words every lane that snaps adds to its tooltip.</summary>
    public const string TOOL_TIP_SUFFIX = " · things snap together while you drag; hold Alt to drag freely";

    /// <summary>True when the drag may snap: Alt is not held.</summary>
    public static bool IsOn(KeyModifiers modifiers) => !modifiers.HasFlag(KeyModifiers.Alt);

    /// <summary>
    /// The snap point nearest <paramref name="ms"/> and within <paramref name="reachMs"/> of it, from
    /// <paramref name="targets"/> and the extra ones; null when none is that close.
    /// </summary>
    public static long? Nearest(double ms, IEnumerable<long>? targets, double reachMs, params long?[] extra)
    {
        long? best = null;
        var bestDistance = reachMs;
        foreach (var target in (targets ?? []).Concat(extra.OfType<long>()))
        {
            var distance = Math.Abs(target - ms);
            if (distance <= bestDistance)
            {
                best = target;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>A thin dashed line down the lane at <paramref name="x"/>, where a drag has snapped.</summary>
    public static void DrawLine(DrawingContext context, IBrush brush, double x, double height)
    {
        Pen pen = new(brush, LINE_THICKNESS, new DashStyle([DASH, DASH], 0));
        context.DrawLine(pen, new Point(x, 0), new Point(x, height));
    }
}
