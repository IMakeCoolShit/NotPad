using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using NotPad.ViewModels;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The voice-over and music lanes, and snapping: a voice-over dragged to a new time, trimmed and made louder on its lane,
/// the music's volume line, and drags that snap to edges and marks unless Alt is held.
/// </summary>
public sealed class VoiceLaneTests
{
    private const double WIDTH = 416;
    private const double DURATION_MS = 10_000;
    private const double LANE_HEIGHT = 40;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public void TrimmedTo_KeepsTheWordsInPlace_AndStaysInsideTheFile()
    {
        VoiceOver voice = new(Guid.NewGuid(), "v.wav", "v.wav", 4_000, 2_000, FileLengthMs: 4_000);

        var trimmed = voice.TrimmedTo(3_000, 5_000);
        Assert.Equal(3_000, trimmed.AtResultMs);
        Assert.Equal(1_000, trimmed.FromMs);
        Assert.Equal(2_000, trimmed.LengthMs);
        Assert.True(trimmed.IsTrimmed);

        // Ends past the file come back to it, and bringing the ends back out restores the whole take.
        var whole = trimmed.TrimmedTo(0, 99_000);
        Assert.Equal(2_000, whole.AtResultMs);
        Assert.Equal(0, whole.FromMs);
        Assert.Equal(4_000, whole.LengthMs);
        Assert.False(whole.IsTrimmed);

        // Never shorter than the shortest voice-over.
        Assert.Equal(VoiceOver.MIN_LENGTH_MS, voice.TrimmedTo(3_000, 3_010).LengthMs);
    }

    [Fact]
    public void TrimmedVoice_IsCutTheSameWayInTheSaveAndThePlayback()
    {
        var voice = new VoiceOver(Guid.NewGuid(), "v.wav", "v.wav", 4_000, 2_000, FileLengthMs: 4_000).TrimmedTo(3_000, 4_500);
        var edits = EditDecisionList.Whole((long)DURATION_MS).WithVoice(voice);

        var save = string.Join(' ', Mp4Cutter.BuildArguments("in.mp4", edits, true, FfmpegArgumentsBuilder.LIBX264, "out.mp4", null, 240, 320));
        var playback = string.Join(' ', VoiceMixer.Arguments(new PlaybackVoices([voice], 0), 48_000, 2, 1));

        Assert.Contains("atrim=start=1:end=2.5,asetpts=PTS-STARTPTS", save, StringComparison.Ordinal);
        Assert.Contains("adelay=delays=3000", save, StringComparison.Ordinal);
        Assert.Contains("atrim=start=1:end=2.5,asetpts=PTS-STARTPTS", playback, StringComparison.Ordinal);
    }

    [Fact]
    public void Nearest_TakesTheClosestTargetWithinReach()
    {
        Assert.Equal(1_000, TimelineSnap.Nearest(1_040, [500, 1_000, 1_100], 100));
        Assert.Null(TimelineSnap.Nearest(1_300, [500, 1_000], 100));
        Assert.Equal(1_290, TimelineSnap.Nearest(1_300, [500, 1_000], 100, 1_290));
        Assert.True(TimelineSnap.IsOn(KeyModifiers.None));
        Assert.False(TimelineSnap.IsOn(KeyModifiers.Alt));
    }

    [Fact]
    public void SnapTargets_AreEdgesMarksCaptionsAndVoiceOvers()
    {
        var voice = new VoiceOver(Guid.NewGuid(), "v.wav", "v.wav", 1_000, 2_000, FileLengthMs: 1_000);
        var edits = EditDecisionList.Whole((long)DURATION_MS).Cut(4_000, 5_000).WithVoice(voice);

        var targets = VideoEditorViewModel.SnapTargetsOf(edits, 6_000, 7_000);

        Assert.Equal([0, 2_000, 3_000, 4_000, 5_000, 6_000, 7_000, 10_000], targets);
    }

    [Fact]
    public Task Timeline_DragSnapsToANearbyEdge_AndAltDragsFreelyAsync() => RunTimelineAsync((window, timeline) =>
    {
        timeline.SnapTargets = [5_000];
        var near = At(window, timeline, 5_080);

        window.MouseDown(At(window, timeline, 1_000), MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(near, RawInputModifiers.LeftMouseButton);
        Assert.Equal(5_000, timeline.PositionMs, 0);
        Assert.Equal(5_000, timeline.SnappedMs);
        window.MouseUp(near, MouseButton.Left, RawInputModifiers.None);
        Assert.Null(timeline.SnappedMs);

        window.MouseDown(At(window, timeline, 2_500), MouseButton.Left, RawInputModifiers.Alt);
        window.MouseMove(near, RawInputModifiers.LeftMouseButton | RawInputModifiers.Alt);
        Assert.InRange(timeline.PositionMs, 5_050, 5_110);
        Assert.Null(timeline.SnappedMs);
        window.MouseUp(near, MouseButton.Left, RawInputModifiers.Alt);
    });

    [Fact]
    public Task VoiceLane_DragMovesTheVoiceOver_SnappingToAnEdgeAsync() => RunVoiceLaneAsync((window, lane, voice, edited) =>
    {
        lane.SnapTargets = [6_000];

        // Grab the middle of the take (2s..4s), below its volume line, and drag it 3.9s later: its start lands on 6s.
        window.MouseDown(LanePoint(window, lane, 3_000, 0.9), MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(LanePoint(window, lane, 5_000, 0.9), RawInputModifiers.LeftMouseButton);
        window.MouseMove(LanePoint(window, lane, 6_900, 0.9), RawInputModifiers.LeftMouseButton);
        Assert.Equal(6_000, lane.SnappedMs);
        window.MouseUp(LanePoint(window, lane, 6_900, 0.9), MouseButton.Left, RawInputModifiers.None);

        var move = Assert.Single(edited);
        Assert.Equal(VoiceEdit.Move, move.Kind);
        Assert.Equal(voice, move.Before);
        Assert.Equal(6_000, move.After.AtResultMs);
    });

    [Fact]
    public Task VoiceLane_DragAnEndTrims_AndTheLineSetsTheVolumeAsync() => RunVoiceLaneAsync((window, lane, _, edited) =>
    {
        window.MouseDown(LanePoint(window, lane, 4_000, 0.9), MouseButton.Left, RawInputModifiers.Alt);
        window.MouseMove(LanePoint(window, lane, 3_000, 0.9), RawInputModifiers.LeftMouseButton | RawInputModifiers.Alt);
        window.MouseUp(LanePoint(window, lane, 3_000, 0.9), MouseButton.Left, RawInputModifiers.Alt);

        var trim = Assert.Single(edited);
        Assert.Equal(VoiceEdit.Trim, trim.Kind);
        Assert.Equal(2_000, trim.After.AtResultMs);
        Assert.InRange(trim.After.LengthMs, 950, 1_050);

        // The line sits at the volume (1 of 2: half way down); dragging it to the top doubles it.
        window.MouseDown(LanePoint(window, lane, 2_500, 0.5), MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(LanePoint(window, lane, 2_500, 0), RawInputModifiers.LeftMouseButton);
        window.MouseUp(LanePoint(window, lane, 2_500, 0), MouseButton.Left, RawInputModifiers.None);

        var volume = edited[1];
        Assert.Equal(VoiceEdit.Volume, volume.Kind);
        Assert.Equal(VoiceOver.MAX_VOLUME, volume.After.Volume, 2);
    });

    [Fact]
    public Task MusicLane_DragItsLine_SetsTheVolumeAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                MusicLane lane = new()
                {
                    Width = WIDTH,
                    Height = LANE_HEIGHT,
                    DurationMs = DURATION_MS,
                    Edits = EditDecisionList.Whole((long)DURATION_MS).WithMusic(new BackgroundMusic("m.wav", "m.wav", 4_000)),
                    VolumePercent = 50
                };
                Window window = new() { Width = 500, Height = 120, Content = lane };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    var x = WIDTH / 2;
                    window.MouseDown(lane.TranslatePoint(new Point(x, lane.VolumeLineY), window)!.Value, MouseButton.Left, RawInputModifiers.None);
                    window.MouseMove(lane.TranslatePoint(new Point(x, LANE_HEIGHT * 0.75), window)!.Value, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(lane.TranslatePoint(new Point(x, LANE_HEIGHT * 0.75), window)!.Value, MouseButton.Left, RawInputModifiers.None);

                    Assert.Equal(Math.Round(0.25 * BackgroundMusic.MAX_VOLUME * 100), lane.VolumePercent);
                    Assert.Equal(0, lane.PositionMs);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    private static Point At(Window window, EditTimeline timeline, double ms) =>
        timeline.TranslatePoint(new Point(EditTimeline.XAtMs(ms, timeline.Bounds.Width, DURATION_MS), EditTimeline.TRACK_TOP + 20), window)!.Value;

    private static Point LanePoint(Window window, VoiceLane lane, double ms, double heightShare) =>
        lane.TranslatePoint(new Point(EditTimeline.XAtMs(ms, lane.Bounds.Width, DURATION_MS), lane.Bounds.Height * heightShare), window)!.Value;

    private static Task RunTimelineAsync(Action<Window, EditTimeline> body) =>
        _session.Value.Dispatch(
            () =>
            {
                EditTimeline timeline = new() { Width = WIDTH, Height = 64, DurationMs = DURATION_MS, KeptRanges = [new TimeRange(0, (long)DURATION_MS)] };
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

    private static Task RunVoiceLaneAsync(Action<Window, VoiceLane, VoiceOver, List<VoiceEditedEventArgs>> body) =>
        _session.Value.Dispatch(
            () =>
            {
                VoiceOver voice = new(Guid.NewGuid(), "v.wav", "take", 2_000, 2_000, FileLengthMs: 2_000);
                VoiceLane lane = new()
                {
                    Width = WIDTH,
                    Height = LANE_HEIGHT,
                    DurationMs = DURATION_MS,
                    Edits = EditDecisionList.Whole((long)DURATION_MS).WithVoice(voice),
                    PositionMs = 9_500
                };
                List<VoiceEditedEventArgs> edited = [];
                lane.VoiceEdited += (_, e) => edited.Add(e);
                Window window = new() { Width = 500, Height = 120, Content = lane };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    body(window, lane, voice, edited);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);
}
