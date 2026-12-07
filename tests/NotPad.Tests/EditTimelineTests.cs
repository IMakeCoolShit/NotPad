using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.Recording.Editing;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>The editor's timeline: its scale, and a click or drag moving the playhead with seek start and end around it.</summary>
public sealed class EditTimelineTests
{
    private const double WIDTH = 416;   // a usable track of 400 between the paddings
    private const double DURATION_MS = 10_000;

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

        var quarter = timeline.TranslatePoint(new Point(EditTimeline.XAtMs(2_500, timeline.Bounds.Width, DURATION_MS), 20), window)!.Value;
        window.MouseDown(quarter, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(quarter, MouseButton.Left, RawInputModifiers.None);

        Assert.Equal(["start", "end@2500"], events);
    });

    [Fact]
    public Task Drag_FollowsThePointerAsync() => RunAsync((window, timeline) =>
    {
        var start = timeline.TranslatePoint(new Point(EditTimeline.XAtMs(1_000, timeline.Bounds.Width, DURATION_MS), 20), window)!.Value;
        var end = timeline.TranslatePoint(new Point(EditTimeline.XAtMs(7_500, timeline.Bounds.Width, DURATION_MS), 20), window)!.Value;

        window.MouseDown(start, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Assert.Equal(7_500, timeline.PositionMs, 0);

        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        Assert.Equal(7_500, timeline.PositionMs, 0);
    });

    private static Task RunAsync(Action<Window, EditTimeline> body) =>
        _session.Value.Dispatch(
            () =>
            {
                EditTimeline timeline = new()
                {
                    Width = WIDTH,
                    Height = 44,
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
