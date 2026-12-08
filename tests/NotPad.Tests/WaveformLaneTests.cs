using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The sound lane as a place to seek: a click or drag on the waveform moves the playhead exactly as the same spot on the
/// timeline above it does, zoomed or not, and the two lanes zoom and scroll together.
/// </summary>
public sealed class WaveformLaneTests
{
    private const double WIDTH = 416;
    private const double DURATION_MS = 10_000;
    private const double LANE_Y = 20;
    private const double TIMELINE_Y = EditTimeline.TRACK_TOP + 20;
    private const int TONE_BUCKETS = 2_000;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task Click_MovesThePlayheadBetweenSeekStartAndEndAsync() => RunAsync((window, _, lane) =>
    {
        List<string> events = [];
        lane.SeekStarted += (_, _) => events.Add("start");
        lane.SeekEnded += (_, _) => events.Add($"end@{lane.PositionMs:0}");

        var point = LaneAt(window, lane, 2_500);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(["start", "end@2500"], events);
    });

    [Fact]
    public Task FadeHandle_DraggedIn_FadesThatEdge_AndTheVolumeLineSetsTheGainAsync() => RunAsync((window, _, lane) =>
    {
        lane.Edits = EditDecisionList.Whole((long)DURATION_MS).Cut(4_000, 6_000);
        Dispatcher.UIThread.RunJobs();
        List<string> changes = [];
        lane.PartFadeDragged += (_, e) => changes.Add($"{e.Edge}@{e.EdgeMs}:{Math.Round(e.LengthMs / 100.0) * 100}");
        lane.PartVolumeDragged += (_, e) => changes.Add($"volume {e.Part.StartMs}-{e.Part.EndMs}:{e.Gain:0.00}");
        var startPositionMs = lane.PositionMs;
        window.CaptureRenderedFrame();
        Assert.Equal(4, lane.DrawnHandles);

        // The first part's fade-in handle sits on its volume line, just in from its start.
        var lineY = VolumeLineY(lane);
        var handle = lane.TranslatePoint(new Point(LaneX(lane, 0) + 4.5, lineY), window)!.Value;
        window.MouseDown(handle, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(LaneAtY(window, lane, 1_000, lineY), RawInputModifiers.LeftMouseButton);
        window.MouseUp(LaneAtY(window, lane, 1_000, lineY), MouseButton.Left, RawInputModifiers.None);

        // The second part's line dragged to the lane's top: as loud as the line shows.
        window.MouseDown(LaneAtY(window, lane, 8_000, lineY), MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(LaneAtY(window, lane, 8_000, 0), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal("In@0:1000", changes[^3]);
        Assert.Equal("volume 6000-10000:1.50", changes[^1]);
        Assert.Equal(startPositionMs, lane.PositionMs);
    });

    [Fact]
    public Task Drag_FollowsThePointerAsync() => RunAsync((window, _, lane) =>
    {
        window.MouseDown(LaneAt(window, lane, 500), MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(LaneAt(window, lane, 7_500), RawInputModifiers.LeftMouseButton);
        Assert.Equal(7_500, lane.PositionMs, 0);

        window.MouseUp(LaneAt(window, lane, 7_500), MouseButton.Left, RawInputModifiers.None);
        Assert.Equal(7_500, lane.PositionMs, 0);
    });

    [Theory]
    [InlineData(37.0)]
    [InlineData(208.5)]
    [InlineData(399.0)]
    public Task Click_MeansTheSameMomentAsTheTimelineAtThatXAsync(double x) => RunAsync((window, timeline, lane) =>
    {
        ClickAtX(window, timeline, x, TIMELINE_Y);
        var onTimeline = timeline.PositionMs;
        timeline.PositionMs = 0;

        ClickAtX(window, lane, x, LANE_Y);

        Assert.Equal(onTimeline, lane.PositionMs, 6);
    });

    [Fact]
    public Task Zoomed_BothLanesShowTheSamePartAsync() => RunAsync((window, timeline, lane) =>
    {
        var viewport = (TimelineViewport)lane.Viewport!;
        viewport.ZoomBy(4, 6_000);
        Dispatcher.UIThread.RunJobs();

        ClickAtX(window, timeline, 100, TIMELINE_Y);
        var onTimeline = timeline.PositionMs;
        ClickAtX(window, lane, 100, LANE_Y);

        Assert.Equal(onTimeline, lane.PositionMs, 6);
        Assert.InRange(lane.PositionMs, viewport.StartMs, viewport.EndMs);
        Assert.Equal(viewport.StartMs + ((100 - EditTimeline.TRACK_PADDING) / (WIDTH - (2 * EditTimeline.TRACK_PADDING)) * viewport.LengthMs), lane.PositionMs, 6);
    });

    [Fact]
    public Task CtrlWheelOnTheWaveform_ZoomsTheTimelineTooAsync() => RunAsync((window, timeline, lane) =>
    {
        window.MouseWheel(LaneAt(window, lane, 5_000), new Vector(0, 1), RawInputModifiers.Control);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(DURATION_MS / TimelineViewport.ZOOM_STEP, timeline.Viewport!.LengthMs);
        using (window.CaptureRenderedFrame())
        {
            Assert.True(lane.DrawnColumns > 0);
        }

        // Plain wheel now scrolls both, and the timeline's ruler is on the zoomed scale.
        var before = timeline.Viewport.StartMs;
        window.MouseWheel(LaneAt(window, lane, 5_000), new Vector(0, -1), RawInputModifiers.None);
        Assert.True(timeline.Viewport.StartMs > before);
        Assert.Equal(1_000, timeline.ShownRulerStepMs);
    });

    [Fact]
    public Task ShiftDrag_SelectsTheDraggedSpanAsync() => RunAsync((window, _, lane) =>
    {
        window.MouseDown(LaneAt(window, lane, 8_000), MouseButton.Left, RawInputModifiers.Shift);
        window.MouseMove(LaneAt(window, lane, 6_500), RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
        window.MouseUp(LaneAt(window, lane, 6_500), MouseButton.Left, RawInputModifiers.Shift);

        Assert.Equal(6_500, lane.InMs);
        Assert.Equal(8_000, lane.OutMs);
    });

    [Fact]
    public Task DoubleClick_SelectsTheKeptPartUnderItAsync() => RunAsync((window, _, lane) =>
    {
        var point = LaneAt(window, lane, 8_000);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(6_000, lane.InMs);
        Assert.Equal(10_000, lane.OutMs);
    });

    [Fact]
    public Task SplitPoints_AreDrawnThroughTheSound_AndADoubleClickSelectsThePartAsync() => RunAsync((window, _, lane) =>
    {
        lane.Segments = [new TimeRange(0, 4_000), new TimeRange(6_000, 8_000), new TimeRange(8_000, 10_000)];
        using (window.CaptureRenderedFrame())
        {
            Assert.Equal(1, lane.DrawnSplits);
        }

        var point = LaneAt(window, lane, 9_000);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal((8_000L, 10_000L), (lane.InMs!.Value, lane.OutMs!.Value));
    });

    [Fact]
    public Task RightClick_AsksForTheMenuAtTheMomentUnderItAsync() => RunAsync((window, _, lane) =>
    {
        long? asked = null;
        lane.MenuRequested += (_, e) => asked = e.SourceMs;
        lane.PositionMs = 1_000;

        var point = LaneAt(window, lane, 7_000);
        window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);

        Assert.Equal(7_000d, asked!.Value, 30d);
        Assert.Equal(1_000, lane.PositionMs, 0);
    });

    [Fact]
    public Task Hover_ShowsAHandAndDoesNotMoveThePlayheadAsync() => RunAsync((window, _, lane) =>
    {
        lane.PositionMs = 5_000;

        window.MouseMove(LaneAt(window, lane, 8_000), RawInputModifiers.None);

        Assert.Equal(5_000, lane.PositionMs, 0);
        Assert.NotNull(lane.Cursor);
        Assert.Equal(StandardCursorType.Hand.ToString(), lane.Cursor!.ToString());
    });

    [Fact]
    public Task Muted_IsDrawnFlatAndHatched_OnlyWhereKept_AndQuietPartsAreMarkedAsync() => RunAsync((window, _, lane) =>
    {
        // Kept: [0, 4000) and [6000, 10000). The muted stretch [3000, 7000) shows as two bands, either side of the cut.
        lane.MutedRanges = [new TimeRange(3_000, 7_000)];
        lane.QuietRanges = [new TimeRange(8_000, 9_000)];
        using (window.CaptureRenderedFrame())
        {
            Assert.Equal(2, lane.DrawnMuted);
            Assert.Equal(1, lane.DrawnQuiet);
            Assert.True(lane.DrawnMutedColumns > 0);
        }

        lane.MutedRanges = [];
        lane.QuietRanges = null;
        using (window.CaptureRenderedFrame())
        {
            Assert.Equal(0, lane.DrawnMuted);
            Assert.Equal(0, lane.DrawnQuiet);
            Assert.Equal(0, lane.DrawnMutedColumns);
        }
    });
    /// <summary>Where a part playing as recorded draws its volume line: two thirds of the way up the lane.</summary>
    private static double VolumeLineY(WaveformLane lane) => lane.Bounds.Height - 3 - ((lane.Bounds.Height - 6) / 1.5);

    private static double LaneX(WaveformLane lane, double ms) =>
        EditTimeline.XAtMs(ms, lane.Bounds.Width, lane.Viewport!.StartMs, lane.Viewport!.LengthMs);

    private static Point LaneAtY(Window window, WaveformLane lane, double ms, double y) =>
        lane.TranslatePoint(new Point(LaneX(lane, ms), y), window)!.Value;

    private static Point LaneAt(Window window, WaveformLane lane, double ms)
    {
        var viewport = lane.Viewport!;
        var x = EditTimeline.XAtMs(ms, lane.Bounds.Width, viewport.StartMs, viewport.LengthMs);
        return lane.TranslatePoint(new Point(x, LANE_Y), window)!.Value;
    }

    [Fact]
    public Task Zoomed_ShiftDragPastTheEdge_ScrollsBothLanesAndStretchesTheSelectionAsync() => RunAsync((window, timeline, lane) =>
    {
        var viewport = lane.Viewport!;
        viewport.ZoomBy(5, 0);
        Dispatcher.UIThread.RunJobs();
        var start = LaneAt(window, lane, 1_000);
        var past = lane.TranslatePoint(new Point(WIDTH + 40, LANE_Y), window)!.Value;

        window.MouseDown(start, MouseButton.Left, RawInputModifiers.Shift);
        window.MouseMove(past, RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
        for (var step = 0; step < 4; step++)
        {
            Assert.True(lane.AutoScroll.Step(100));
        }

        window.MouseUp(past, MouseButton.Left, RawInputModifiers.Shift);

        // One viewport: the timeline above has scrolled with the sound lane.
        Assert.Same(viewport, timeline.Viewport);
        Assert.True(viewport.StartMs > 0);
        Assert.Equal(1_000, lane.InMs);
        Assert.Equal((long)viewport.EndMs, lane.OutMs);
        Assert.False(lane.AutoScroll.IsScrolling);
    });

    private static void ClickAtX(Window window, Control control, double x, double y)
    {
        var point = control.TranslatePoint(new Point(x, y), window)!.Value;
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);

        // Far enough apart in time that the next press is not taken for a double-click.
        window.MouseMove(new Point(0, 0), RawInputModifiers.None);
    }

    private static Task RunAsync(Action<Window, EditTimeline, WaveformLane> body) =>
        _session.Value.Dispatch(
            () =>
            {
                TimelineViewport viewport = new();
                viewport.Reset(DURATION_MS);
                IReadOnlyList<TimeRange> kept = [new TimeRange(0, 4_000), new TimeRange(6_000, 10_000)];
                EditTimeline timeline = new()
                {
                    Width = WIDTH,
                    Height = 64,
                    DurationMs = DURATION_MS,
                    KeptRanges = kept,
                    Viewport = viewport
                };
                WaveformLane lane = new()
                {
                    Width = WIDTH,
                    Height = 48,
                    DurationMs = DURATION_MS,
                    KeptRanges = kept,
                    Viewport = viewport,
                    Peaks = Tone()
                };
                StackPanel lanes = new() { Children = { timeline, lane } };
                Window window = new() { Width = 500, Height = 200, Content = lanes };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    body(window, timeline, lane);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    /// <summary>A steady half-scale sound across the whole recording.</summary>
    private static AudioPeaks Tone()
    {
        var minimums = Enumerable.Repeat(-0.5f, TONE_BUCKETS).ToArray();
        var maximums = Enumerable.Repeat(0.5f, TONE_BUCKETS).ToArray();
        return new AudioPeaks(minimums, maximums, (long)DURATION_MS);
    }
}
