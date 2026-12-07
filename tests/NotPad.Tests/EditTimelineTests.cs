using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>The editor's timeline: its scale, and a click or drag moving the playhead with seek start and end around it.</summary>
public sealed class EditTimelineTests
{
    private const double WIDTH = 416;   // a usable track of 400 between the paddings
    private const double DURATION_MS = 10_000;
    private const double TRACK_Y = EditTimeline.TRACK_TOP + 20;   // inside the track, below the ruler

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Theory]
    [InlineData(0)]
    [InlineData(2_500)]
    [InlineData(10_000)]
    public void MsAtX_RoundTripsXAtMs(double ms) =>
        Assert.Equal(ms, EditTimeline.MsAtX(EditTimeline.XAtMs(ms, WIDTH, DURATION_MS), WIDTH, DURATION_MS), 6);

    [Fact]
    public void MsAtX_OutsideTheTrack_IsClampedToTheRecording()
    {
        Assert.Equal(0, EditTimeline.MsAtX(-50, WIDTH, DURATION_MS));
        Assert.Equal(DURATION_MS, EditTimeline.MsAtX(WIDTH + 50, WIDTH, DURATION_MS));
    }

    [Fact]
    public void MsAtX_NoDurationOrNoRoom_IsZero()
    {
        Assert.Equal(0, EditTimeline.MsAtX(100, WIDTH, 0));
        Assert.Equal(0, EditTimeline.MsAtX(5, EditTimeline.TRACK_PADDING, DURATION_MS));
    }

    [Fact]
    public Task Click_MovesThePlayheadBetweenSeekStartAndEndAsync() => RunAsync((window, timeline) =>
    {
        List<string> events = [];
        timeline.SeekStarted += (_, _) => events.Add("start");
        timeline.SeekEnded += (_, _) => events.Add($"end@{timeline.PositionMs:0}");

        var quarter = timeline.TranslatePoint(new Point(EditTimeline.XAtMs(2_500, timeline.Bounds.Width, DURATION_MS), TRACK_Y), window)!.Value;
        window.MouseDown(quarter, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(quarter, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(["start", "end@2500"], events);
    });

    [Fact]
    public Task Drag_FollowsThePointerAsync() => RunAsync((window, timeline) =>
    {
        var start = timeline.TranslatePoint(new Point(EditTimeline.XAtMs(500, timeline.Bounds.Width, DURATION_MS), TRACK_Y), window)!.Value;
        var end = timeline.TranslatePoint(new Point(EditTimeline.XAtMs(7_500, timeline.Bounds.Width, DURATION_MS), TRACK_Y), window)!.Value;

        window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.Equal(7_500, timeline.PositionMs, 0);

        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        Assert.Equal(7_500, timeline.PositionMs, 0);
    });

    [Fact]
    public void RulerStep_IsTheSmallestNiceStepWithRoomForALabel()
    {
        Assert.Equal(2_000, EditTimeline.RulerStepMs(WIDTH, DURATION_MS));
        Assert.Equal(60_000, EditTimeline.RulerStepMs(WIDTH, 300_000));
        Assert.Equal(200, EditTimeline.RulerStepMs(WIDTH, 1_000));
    }

    [Fact]
    public Task DragStartHandle_RequestsOneTrimWhenLetGoAsync() => RunAsync((window, timeline) =>
    {
        List<string> events = [];
        timeline.SeekStarted += (_, _) => events.Add("start");
        timeline.SeekEnded += (_, _) => events.Add("end");
        timeline.TrimRequested += (_, e) => events.Add($"trim {e.Range.StartMs}-{e.Range.EndMs}");

        window.MouseDown(At(window, timeline, 0), MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(At(window, timeline, 250), RawInputModifiers.LeftMouseButton);
        window.MouseMove(At(window, timeline, 500), RawInputModifiers.LeftMouseButton);
        Assert.Equal(500, timeline.PositionMs, 0);
        window.MouseUp(At(window, timeline, 500), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(["start", "trim 500-10000", "end"], events);
    });

    [Fact]
    public Task DragEndHandle_ShowsTheLastKeptFrameAsync() => RunAsync((window, timeline) =>
    {
        TimeRange? trimmed = null;
        timeline.TrimRequested += (_, e) => trimmed = e.Range;

        window.MouseDown(At(window, timeline, 10_000), MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(At(window, timeline, 8_000), RawInputModifiers.LeftMouseButton);
        Assert.Equal(7_999, timeline.PositionMs, 0);
        window.MouseUp(At(window, timeline, 8_000), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(new TimeRange(0, 8_000), trimmed);
    });

    [Fact]
    public Task HandleLetGoWhereItWas_RequestsNoTrimAsync() => RunAsync((window, timeline) =>
    {
        var trims = 0;
        timeline.TrimRequested += (_, _) => trims++;

        window.MouseDown(At(window, timeline, 0), MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(At(window, timeline, 0), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(0, trims);
    });

    [Fact]
    public Task ClickNearAHandle_RequestsNoTrimAsync() => RunAsync((window, timeline) =>
    {
        var trims = 0;
        timeline.TrimRequested += (_, _) => trims++;

        // 4px right of the start handle: within reach of it, but a click, not a drag.
        window.MouseDown(At(window, timeline, 100), MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(At(window, timeline, 100), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(0, trims);
    });

    [Theory]
    [InlineData(2_000)]
    [InlineData(2_200)]
    public Task ClickOnAHandle_OfAFrameShorterThanTheShortestResult_RequestsNoTrimAsync(double handleMs) => RunAsync((window, timeline) =>
    {
        timeline.KeptRanges = [new TimeRange(2_000, 2_200)];
        var trims = 0;
        timeline.TrimRequested += (_, _) => trims++;

        window.MouseDown(At(window, timeline, handleMs), MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(At(window, timeline, handleMs), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(0, trims);
    });

    [Fact]
    public Task ClickNearAFlag_LeavesTheMarkWhereItWasAsync() => RunAsync((window, timeline) =>
    {
        window.MouseDown(At(window, timeline, 1_100), MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(At(window, timeline, 1_100), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(1_000, timeline.InMs);
        Assert.Equal(1_000, timeline.PositionMs, 0);
    });

    [Fact]
    public Task DragInFlag_MovesTheMarkAndThePlayheadAsync() => RunAsync((window, timeline) =>
    {
        window.MouseDown(At(window, timeline, 1_000), MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(At(window, timeline, 2_000), RawInputModifiers.LeftMouseButton);
        window.MouseUp(At(window, timeline, 2_000), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(2_000, timeline.InMs);
        Assert.Equal(3_000, timeline.OutMs);
        Assert.Equal(2_000, timeline.PositionMs, 0);
    });

    [Fact]
    public Task DragInFlag_PastTheOutMark_StopsShortOfItAsync() => RunAsync((window, timeline) =>
    {
        window.MouseDown(At(window, timeline, 1_000), MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(At(window, timeline, 5_000), RawInputModifiers.LeftMouseButton);
        window.MouseUp(At(window, timeline, 5_000), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(2_999, timeline.InMs);
    });

    [Fact]
    public Task ShiftDrag_SelectsTheDraggedSpanAsync() => RunAsync((window, timeline) =>
    {
        window.MouseDown(At(window, timeline, 8_000), MouseButton.Left, RawInputModifiers.Shift);
        window.MouseMove(At(window, timeline, 6_500), RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
        window.MouseUp(At(window, timeline, 6_500), MouseButton.Left, RawInputModifiers.Shift);

        Assert.Equal(6_500, timeline.InMs);
        Assert.Equal(8_000, timeline.OutMs);
    });

    [Fact]
    public Task Hover_DoesNotMoveThePlayheadAsync() => RunAsync((window, timeline) =>
    {
        timeline.PositionMs = 5_000;

        window.MouseMove(At(window, timeline, 8_000), RawInputModifiers.None);

        Assert.Equal(5_000, timeline.PositionMs, 0);
    });

    [Fact]
    public Task DoubleClick_SelectsTheKeptPartUnderItAsync() => RunAsync((window, timeline) =>
    {
        var point = At(window, timeline, 8_000);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(6_000, timeline.InMs);
        Assert.Equal(10_000, timeline.OutMs);
    });

    [Fact]
    public Task Zoomed_AClickMeansTheMomentShownThereAsync() => RunAsync((window, timeline) =>
    {
        var viewport = ZoomTo(timeline, 4_000, 2_000);
        var x = EditTimeline.XAtMs(4_500, timeline.Bounds.Width, viewport.StartMs, viewport.LengthMs);
        var point = timeline.TranslatePoint(new Point(x, TRACK_Y), window)!.Value;

        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(4_500, timeline.PositionMs, 0);
    });

    [Fact]
    public Task Zoomed_TheRulerStepShrinksSoLabelsStayReadableAsync() => RunAsync((_, timeline) =>
    {
        Assert.Equal(2_000, timeline.ShownRulerStepMs);

        ZoomTo(timeline, 0, 2_000);

        Assert.Equal(500, timeline.ShownRulerStepMs);
    });

    [Fact]
    public Task Zoomed_AMarkOutOfSightCannotBeGrabbedAtTheEdgeAsync() => RunAsync((window, timeline) =>
    {
        // The in mark (1 s) is left of the part shown; a press at the left edge scrubs instead of moving it.
        var viewport = ZoomTo(timeline, 5_000, 5_000);
        var edge = timeline.TranslatePoint(new Point(EditTimeline.TRACK_PADDING, TRACK_Y), window)!.Value;

        window.MouseDown(edge, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(edge + new Point(20, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(edge + new Point(20, 0), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(1_000, timeline.InMs);
        Assert.InRange(timeline.PositionMs, viewport.StartMs, viewport.EndMs);
    });

    [Fact]
    public Task CtrlWheel_ZoomsAboutThePointerAsync() => RunAsync((window, timeline) =>
    {
        TimelineViewport viewport = new();
        viewport.Reset(DURATION_MS);
        timeline.Viewport = viewport;

        window.MouseWheel(At(window, timeline, 2_500), new Vector(0, 1), RawInputModifiers.Control);

        Assert.Equal(DURATION_MS / TimelineViewport.ZOOM_STEP, viewport.LengthMs);
        Assert.Equal(0.25, (2_500 - viewport.StartMs) / viewport.LengthMs, 2);
    });

    /// <summary>Gives <paramref name="timeline"/> a viewport showing <paramref name="lengthMs"/> from <paramref name="startMs"/>.</summary>
    private static TimelineViewport ZoomTo(EditTimeline timeline, double startMs, double lengthMs)
    {
        TimelineViewport viewport = new();
        viewport.Reset(DURATION_MS);
        viewport.ZoomBy(DURATION_MS / lengthMs, 0);
        viewport.StartMs = startMs;
        timeline.Viewport = viewport;
        Dispatcher.UIThread.RunJobs();
        return viewport;
    }

    /// <summary>The window point over <paramref name="ms"/>, halfway down the track.</summary>
    private static Point At(Window window, EditTimeline timeline, double ms) =>
        timeline.TranslatePoint(new Point(EditTimeline.XAtMs(ms, timeline.Bounds.Width, DURATION_MS), TRACK_Y), window)!.Value;

    private static Task RunAsync(Action<Window, EditTimeline> body) =>
        _session.Value.Dispatch(
            () =>
            {
                EditTimeline timeline = new()
                {
                    Width = WIDTH,
                    Height = 64,
                    DurationMs = DURATION_MS,
                    KeptRanges = [new TimeRange(0, 4_000), new TimeRange(6_000, 10_000)],
                    InMs = 1_000,
                    OutMs = 3_000
                };
                Window window = new() { Width = 500, Height = 120, Content = timeline };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    body(window, timeline);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);
}
