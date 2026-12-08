using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using NotPad.Core;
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
    public Task DoubleClick_WithSplitPoints_SelectsTheSegmentUnderItAsync() => RunAsync((window, timeline) =>
    {
        timeline.Segments = [new TimeRange(0, 4_000), new TimeRange(6_000, 8_000), new TimeRange(8_000, 10_000)];
        var point = At(window, timeline, 7_000);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(6_000, timeline.InMs);
        Assert.Equal(8_000, timeline.OutMs);
    });

    [Fact]
    public Task HoverNearASplit_ShowsItsJoinButton_AndClickingItAsksToJoinAsync() => RunAsync((window, timeline) =>
    {
        timeline.Segments = [new TimeRange(0, 4_000), new TimeRange(6_000, 8_000), new TimeRange(8_000, 10_000)];
        List<long> joins = [];
        var seeks = 0;
        timeline.JoinRequested += (_, e) => joins.Add(e.SourceMs);
        timeline.SeekStarted += (_, _) => seeks++;

        window.MouseMove(At(window, timeline, 5_000), RawInputModifiers.None);
        Assert.Null(timeline.HoveredSplitMs);
        window.MouseMove(At(window, timeline, 8_050), RawInputModifiers.None);
        Assert.Equal(8_000, timeline.HoveredSplitMs);

        var x = EditTimeline.XAtMs(8_000, timeline.Bounds.Width, DURATION_MS);
        var button = timeline.TranslatePoint(new Point(x, EditTimeline.TRACK_TOP + 8), window)!.Value;
        window.MouseMove(button, RawInputModifiers.None);
        window.MouseDown(button, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(button, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal([8_000L], joins);
        Assert.Equal(0, seeks);
    });

    [Fact]
    public Task RightClick_AsksForTheMenuWithoutMovingThePlayheadAsync() => RunAsync((window, timeline) =>
    {
        PartClickedEventArgs? asked = null;
        timeline.MenuRequested += (_, e) => asked = e;
        timeline.PositionMs = 500;

        window.MouseDown(At(window, timeline, 7_500), MouseButton.Right, RawInputModifiers.None);
        window.MouseUp(At(window, timeline, 7_500), MouseButton.Right, RawInputModifiers.None);

        Assert.NotNull(asked);
        Assert.Equal(7_500d, asked.SourceMs, 30d);
        Assert.True(asked.ReachMs > 0);
        Assert.Equal(500, timeline.PositionMs, 0);
    });

    [Fact]
    public Task Click_RaisesPartClickedBeforeSeekEnded_ButADragDoesNotAsync() => RunAsync((window, timeline) =>
    {
        List<string> events = [];
        timeline.PartClicked += (_, e) => events.Add($"part@{e.SourceMs}");
        timeline.SeekEnded += (_, _) => events.Add("end");

        window.MouseDown(At(window, timeline, 2_500), MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(At(window, timeline, 2_500), MouseButton.Left, RawInputModifiers.None);
        window.MouseDown(At(window, timeline, 7_000), MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(At(window, timeline, 8_000), RawInputModifiers.LeftMouseButton);
        window.MouseUp(At(window, timeline, 8_000), MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(["part@2500", "end", "end"], events);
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

    [Fact]
    public void AutoScrollRate_IsZeroInsideAndGrowsPastEitherEdge()
    {
        Assert.Equal(0, LaneAutoScroll.RateFor(WIDTH / 2, WIDTH, 2_000));
        Assert.True(LaneAutoScroll.RateFor(EditTimeline.TRACK_PADDING, WIDTH, 2_000) < 0);
        Assert.True(LaneAutoScroll.RateFor(WIDTH - EditTimeline.TRACK_PADDING, WIDTH, 2_000) > 0);
        Assert.True(LaneAutoScroll.RateFor(WIDTH + 60, WIDTH, 2_000) > LaneAutoScroll.RateFor(WIDTH, WIDTH, 2_000));
        Assert.Equal(LaneAutoScroll.MAX_SHARE_PER_SECOND * 2_000, LaneAutoScroll.RateFor(WIDTH + 1_000, WIDTH, 2_000));
    }

    [Fact]
    public Task Zoomed_ScrubPastTheRightEdge_ScrollsOnWithThePlayheadAtTheEdgeAsync() => RunAsync((window, timeline) =>
    {
        var viewport = ZoomTo(timeline, 0, 2_000);
        var start = timeline.TranslatePoint(new Point(WIDTH / 4, TRACK_Y), window)!.Value;
        var past = timeline.TranslatePoint(new Point(WIDTH + 30, TRACK_Y), window)!.Value;

        window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(past, RawInputModifiers.LeftMouseButton);
        Assert.True(timeline.AutoScroll.IsScrolling);
        for (var step = 0; step < 5; step++)
        {
            Assert.True(timeline.AutoScroll.Step(100));
        }

        Assert.True(viewport.StartMs > 0);
        Assert.Equal(viewport.EndMs, timeline.PositionMs, 0);

        window.MouseUp(past, MouseButton.Left, RawInputModifiers.None);
        Assert.False(timeline.AutoScroll.IsScrolling);
    });

    [Fact]
    public Task Zoomed_EndHandleDraggedPastTheLeftEdge_ScrollsBackAndTrimsBeyondWhatWasShownAsync() => RunAsync((window, timeline) =>
    {
        var viewport = ZoomTo(timeline, 8_000, 2_000);
        TimeRange? trimmed = null;
        timeline.TrimRequested += (_, e) => trimmed = e.Range;
        var handle = timeline.TranslatePoint(new Point(EditTimeline.XAtMs(10_000, WIDTH, viewport.StartMs, viewport.LengthMs), TRACK_Y), window)!.Value;
        var past = timeline.TranslatePoint(new Point(-30, TRACK_Y), window)!.Value;

        window.MouseDown(handle, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(past, RawInputModifiers.LeftMouseButton);
        while (timeline.AutoScroll.Step(100) && viewport.StartMs > 7_000)
        {
        }

        window.MouseUp(past, MouseButton.Left, RawInputModifiers.None);

        Assert.True(viewport.StartMs <= 7_000);
        Assert.NotNull(trimmed);
        Assert.Equal(0, trimmed.Value.StartMs);
        Assert.True(trimmed.Value.EndMs < 8_000, $"Trimmed to {trimmed.Value.EndMs}");
    });

    [Fact]
    public Task NotZoomed_ADragToTheEdge_DoesNotScrollAsync() => RunAsync((window, timeline) =>
    {
        var start = At(window, timeline, 5_000);
        var past = timeline.TranslatePoint(new Point(WIDTH + 30, TRACK_Y), window)!.Value;

        window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(past, RawInputModifiers.LeftMouseButton);
        var scrolling = timeline.AutoScroll.IsScrolling;
        window.MouseUp(past, MouseButton.Left, RawInputModifiers.None);

        Assert.False(scrolling);
        Assert.Equal(DURATION_MS, timeline.PositionMs);
    });

    [Fact]
    public void CropToFill_TakesTheMiddleOfThePictureInTheCellsShape()
    {
        Assert.Equal(new Rect(40, 0, 80, 90), EditTimeline.CropToFill(new Size(160, 90), new Size(40, 45)));
        Assert.Equal(new Rect(0, 20, 160, 50), EditTimeline.CropToFill(new Size(160, 90), new Size(320, 100)));
    }

    [Fact]
    public Task Filmstrip_TheTimelineAsksForThePartShownMiddleFirstAsync() => RunAsync((_, timeline) =>
    {
        using EditorFilmstrip filmstrip = new(new BlankFrames(), NullLogSink.Instance);
        timeline.Filmstrip = filmstrip;
        timeline.Viewport = ZoomTo(timeline, 4_000, 2_000);
        using (var context = new RenderTargetBitmap(new PixelSize((int)WIDTH, 64)).CreateDrawingContext())
        {
            timeline.Render(context);
        }

        var wanted = timeline.WantedThumbnails;
        Assert.NotEmpty(wanted);
        Assert.All(wanted, key => Assert.InRange(key, 3_000, 6_000));
        Assert.True(Math.Abs(wanted[0] - 5_000) <= Math.Abs(wanted[^1] - 5_000));
    });

    [Fact]
    public Task SelectedPart_HasAMoveHandle_DraggedToTheStart_AsksToPlayItFirstAsync() => RunAsync((window, timeline) =>
    {
        timeline.Segments = [new TimeRange(0, 4_000), new TimeRange(6_000, 8_000), new TimeRange(8_000, 10_000)];
        timeline.PartOrder = timeline.Segments;
        timeline.InMs = 8_000;
        timeline.OutMs = 10_000;
        Dispatcher.UIThread.RunJobs();
        PartMoveRequestedEventArgs? asked = null;
        timeline.PartMoveRequested += (_, e) => asked = e;
        var before = timeline.PositionMs;

        var grip = timeline.TranslatePoint(Assert.NotNull(timeline.MoveGripCentre), window)!.Value;
        window.MouseMove(grip, RawInputModifiers.None);
        window.MouseDown(grip, MouseButton.Left, RawInputModifiers.None);
        var target = At(window, timeline, 200);
        window.MouseMove(target, RawInputModifiers.LeftMouseButton);
        Assert.Equal(new TimeRange(8_000, 10_000), timeline.MovingPart);
        window.MouseUp(target, MouseButton.Left, RawInputModifiers.None);

        Assert.NotNull(asked);
        Assert.Equal(new TimeRange(8_000, 10_000), asked.Part);
        Assert.Equal(new TimeRange(0, 4_000), asked.Before);
        Assert.Null(timeline.MovingPart);
        Assert.Equal(before, timeline.PositionMs);
    });

    [Fact]
    public Task MoveHandle_LetGoWhereItWas_AsksNothing_AndNoHandleWithoutASelectedPartAsync() => RunAsync((window, timeline) =>
    {
        timeline.Segments = [new TimeRange(0, 4_000), new TimeRange(6_000, 10_000)];
        timeline.PartOrder = timeline.Segments;
        timeline.InMs = 1_000;
        timeline.OutMs = 3_000;
        Dispatcher.UIThread.RunJobs();
        Assert.Null(timeline.MoveGripCentre);

        timeline.InMs = 0;
        timeline.OutMs = 4_000;
        Dispatcher.UIThread.RunJobs();
        var asked = 0;
        timeline.PartMoveRequested += (_, _) => asked++;
        var grip = timeline.TranslatePoint(Assert.NotNull(timeline.MoveGripCentre), window)!.Value;
        window.MouseDown(grip, MouseButton.Left, RawInputModifiers.None);
        var near = At(window, timeline, 300);
        window.MouseMove(near, RawInputModifiers.LeftMouseButton);
        window.MouseUp(near, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(0, asked);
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

    /// <summary>A 16:9 recording with no pictures to give: the filmstrip asks, and gets nothing.</summary>
    private sealed class BlankFrames : IVideoFrameSource
    {
        public long DurationMs => (long)DURATION_MS;

        public int Width => 160;

        public int Height => 90;

        public bool CanPlay => true;

        public long StepMs(long fromMs, int direction) => fromMs;

        public long FrameKeyAt(long positionMs) => positionMs;

        public Task<byte[]> GetFrameAsync(long positionMs, CancellationToken cancellationToken) =>
            Task.FromException<byte[]>(new RecordingEditException("No pictures."));

        public void Dispose()
        {
        }
    }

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
