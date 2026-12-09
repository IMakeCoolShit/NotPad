using System.Diagnostics;
using Avalonia.Threading;
using NotPad.ViewModels;

namespace NotPad.Views.Controls;

/// <summary>
/// Scrolls a zoomed editor lane while something is dragged to, or past, either edge of it, so a handle, a mark or a
/// selection can be taken beyond the part shown without letting go. Both lanes share one viewport, so the timeline and
/// the sound lane scroll together whichever is being dragged on.
/// </summary>
/// <remarks>
/// The further past the edge zone the pointer is, the faster it goes, up to <see cref="MAX_SHARE_PER_SECOND"/> of the
/// shown length a second. Each step scrolls, then drags again at the pointer's last x, so what is held follows the edge.
/// It stops when the pointer comes back, the drag ends, the view stops being zoomed, or the recording's end is reached.
/// </remarks>
internal sealed class LaneAutoScroll(Func<TimelineViewport?> viewport, Action<double> dragTo)
{
    /// <summary>How far inside the track's ends, in pixels, scrolling starts.</summary>
    internal const double EDGE_ZONE = 16;

    /// <summary>The slowest scroll, as a share of the shown length a second: a crawl at the very edge.</summary>
    internal const double MIN_SHARE_PER_SECOND = 0.3;

    /// <summary>The fastest scroll, as a share of the shown length a second.</summary>
    internal const double MAX_SHARE_PER_SECOND = 2.5;

    /// <summary>How far past the edge zone, in pixels, the pointer must go for the fastest scroll.</summary>
    private const double FULL_SPEED_PIXELS = 90;

    private const int TICK_MS = 16;

    /// <summary>The longest step one tick may take, so a stalled UI thread does not jump the view a long way.</summary>
    private const double MAX_STEP_MS = 100;

    private DispatcherTimer? _timer;
    private double _x;
    private double _width;
    private long _lastTick;

    /// <summary>True while the lane is scrolling under a drag.</summary>
    public bool IsScrolling => _timer?.IsEnabled == true;

    /// <summary>
    /// How fast, in milliseconds of recording a second, a lane <paramref name="width"/> wide showing
    /// <paramref name="lengthMs"/> scrolls with the pointer at <paramref name="x"/>: negative to go back, zero inside.
    /// </summary>
    internal static double RateFor(double x, double width, double lengthMs)
    {
        var left = TimelineMetrics.TRACK_PADDING + EDGE_ZONE;
        var right = width - TimelineMetrics.TRACK_PADDING - EDGE_ZONE;
        if (lengthMs <= 0 || right <= left)
        {
            return 0;
        }

        var past = x < left ? x - left : x > right ? x - right : 0;
        if (past == 0)
        {
            return 0;
        }

        var share = Math.Clamp(Math.Abs(past) / FULL_SPEED_PIXELS * MAX_SHARE_PER_SECOND, MIN_SHARE_PER_SECOND, MAX_SHARE_PER_SECOND);
        return Math.Sign(past) * share * lengthMs;
    }

    /// <summary>The pointer moved during a drag: starts or stops scrolling as it nears or leaves an edge.</summary>
    public void Track(double x, double width)
    {
        _x = x;
        _width = width;
        if (viewport() is { IsZoomed: true } shown && RateFor(x, width, shown.LengthMs) != 0)
        {
            Start();
            return;
        }

        Stop();
    }

    /// <summary>The drag ended.</summary>
    public void Stop() => _timer?.Stop();

    /// <summary>One scroll step of <paramref name="elapsedMs"/>; false (and stopped) when there was nothing to scroll.</summary>
    internal bool Step(double elapsedMs)
    {
        if (viewport() is not { IsZoomed: true } shown)
        {
            Stop();
            return false;
        }

        var rate = RateFor(_x, _width, shown.LengthMs);
        var before = shown.StartMs;
        if (rate != 0)
        {
            shown.ScrollBy(rate * Math.Min(elapsedMs, MAX_STEP_MS) / 1_000);
        }

        if (rate == 0 || shown.StartMs == before)
        {
            Stop();
            return false;
        }

        dragTo(_x);
        return true;
    }

    private void Start()
    {
        if (_timer == null)
        {
            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(TICK_MS) };
            _timer.Tick += OnTick;
        }

        if (!_timer.IsEnabled)
        {
            _lastTick = Stopwatch.GetTimestamp();
            _timer.Start();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        var now = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(_lastTick, now).TotalMilliseconds;
        _lastTick = now;
        Step(elapsed);
    }
}
