using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Speeding parts up, close-ups, marks and cleaning the sound up, as data on the edit, as drawn on a frame, as an
/// ffmpeg graph and baked into a .nxrec. Real MP4 saves are in <see cref="SpeedZoomMarksSaveTests"/>.
/// </summary>
/// <remarks>
/// A sped-up part changes how source time maps to result time, which every readout, playback and save leans on: the
/// mapping is checked both ways, through cuts, at the edges.
/// </remarks>
public sealed class SpeedZoomMarksTests
{
    private const long DURATION_MS = 10_000;
    private const int WIDTH = 160;
    private const int HEIGHT = 120;
    private const int FRAME_SPACING_MS = 100;

    [Fact]
    public void SpeedUp_ShortensTheResult_ByThePartsSavedTime()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(2_000, 6_000, 4);

        Assert.Equal([new SpeedRange(new TimeRange(2_000, 6_000), 4)], edits.SpedUp);
        Assert.Equal(7_000, edits.ResultDurationMs);
        Assert.True(edits.HasChanges);
        Assert.True(edits.IsUnchanged, "Nothing is removed: only the speed changed.");
        Assert.Equal(3, edits.Pieces.Count);
    }

    [Fact]
    public void SpeedUp_MapsSourceAndResultTimeBothWays()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(2_000, 6_000, 4);

        Assert.Equal(2_000, edits.ToResultMs(2_000));
        Assert.Equal(2_500, edits.ToResultMs(4_000));
        Assert.Equal(3_000, edits.ToResultMs(6_000));
        Assert.Equal(6_000, edits.ToResultMs(9_000));
        Assert.Equal(4_000, edits.ToSourceMs(2_500));
        Assert.Equal(9_000, edits.ToSourceMs(6_000));
        Assert.Equal([new TimeRange(2_500, 4_000)], edits.InResult(new TimeRange(4_000, 7_000)));
    }

    [Fact]
    public void SpeedUp_WithACut_CountsOnlyWhatIsKept()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(4_000, 5_000).SpeedUp(2_000, 6_000, 2);

        // Kept 0-4 (2-4 at 2x) and 5-10 (5-6 at 2x): 2 + 1 + 0.5 + 4.
        Assert.Equal(7_500, edits.ResultDurationMs);
        Assert.Null(edits.ToResultMs(4_500));
        Assert.Equal(3_000, edits.ToResultMs(5_000));
    }

    [Fact]
    public void SpeedUp_OverAnother_ReplacesTheOverlap_AndNormalSpeedTakesItBack()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(2_000, 6_000, 2).SpeedUp(4_000, 8_000, 8);

        Assert.Equal(
            [new SpeedRange(new TimeRange(2_000, 4_000), 2), new SpeedRange(new TimeRange(4_000, 8_000), 8)],
            edits.SpedUp);
        Assert.Equal(8, edits.SpeedAt(5_000));
        Assert.Equal(1, edits.SpeedAt(9_000));

        var back = edits.NormalSpeed(3_000, 5_000);
        Assert.Equal(
            [new SpeedRange(new TimeRange(2_000, 3_000), 2), new SpeedRange(new TimeRange(5_000, 8_000), 8)],
            back.SpedUp);
    }

    [Fact]
    public void SpeedUp_RefusesAFactorNotOffered() =>
        Assert.Throws<RecordingEditException>(() => EditDecisionList.Whole(DURATION_MS).SpeedUp(0, 1_000, 3));

    [Fact]
    public void SpeedUp_SurvivesCutsAndSplits_AndIsPartOfTheSameEditCheck()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(2_000, 6_000, 4);

        var split = edits.Split(1_000).Cut(7_000, 8_000);

        Assert.Equal(edits.SpedUp, split.SpedUp);
        Assert.False(edits.IsSameEdit(EditDecisionList.Whole(DURATION_MS)));
        Assert.True(edits.IsSameEdit(EditDecisionList.Whole(DURATION_MS).SpeedUp(2_000, 6_000, 4)));
    }

    [Fact]
    public void SoundCleanup_IsAChange_AndSurvivesOtherEdits()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).WithSound(new SoundCleanup(ReduceNoise: true));

        Assert.True(edits.HasChanges);
        Assert.True(edits.Cut(1_000, 2_000).Sound.ReduceNoise);
        Assert.False(edits.IsSameEdit(EditDecisionList.Whole(DURATION_MS)));
        Assert.True(edits.WithSound(SoundCleanup.None).IsSameEdit(EditDecisionList.Whole(DURATION_MS)));
    }

    [Fact]
    public void PlaybackSegments_AreCutWhereTheSpeedChanges_AndPlayFaster()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(2_000, 6_000, 4);

        var segments = PlaybackSegments.From(edits, 1_000);

        Assert.Equal([new TimeRange(1_000, 2_000), new TimeRange(2_000, 6_000), new TimeRange(6_000, 10_000)], segments);
        Assert.Equal(6_000, PlaybackSegments.PlayedMs(segments, edits.SpedUp, 1));
        Assert.Equal(4_000, PlaybackSegments.SourceAt(segments, edits.SpedUp, 1, 1_500));
        Assert.Equal(6_000, PlaybackSegments.SourceAt(segments, edits.SpedUp, 1, 2_000));
        Assert.Equal(3_000, PlaybackSegments.PlayedMs(segments, edits.SpedUp, 2));
    }

    [Fact]
    public void AtempoChain_StepsByTwo_AndKeepsTheRest()
    {
        Assert.Equal("atempo=2", Mp4Cutter.AtempoChain(2));
        Assert.Equal("atempo=2,atempo=2,atempo=2", Mp4Cutter.AtempoChain(8));
        Assert.Equal("atempo=2,atempo=1.5", Mp4Cutter.AtempoChain(3));
        Assert.Equal("atempo=0.5", Mp4Cutter.AtempoChain(0.5));
        Assert.Equal(string.Empty, Mp4Cutter.AtempoChain(1));
    }

    [Fact]
    public void Mp4Graph_SpedUpPart_RetimesPictureAndSound_AndSilencesPastFourTimes()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(2_000, 4_000, 4).SpeedUp(6_000, 8_000, 8);

        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: true, FfmpegArgumentsBuilder.LIBX264, "out.mp4"));

        Assert.Contains("round((PREV_INPTS-60000)/4)+1", graph, StringComparison.Ordinal);
        Assert.Contains("atempo=2,atempo=2,apad", graph, StringComparison.Ordinal);
        Assert.Contains("atempo=2,atempo=2,atempo=2,volume=volume=0", graph, StringComparison.Ordinal);
        // Each piece made exactly its frames on the steady rate, and picture and sound joined apart so neither drifts.
        Assert.Contains("round((PREV_INPTS-60000)/4)+1)',fps=30:round=up:start_time=0,tpad=stop_mode=clone:stop=3,trim=end_frame=15[v1]", graph, StringComparison.Ordinal);
        Assert.Contains("concat=n=5:v=1:a=0,settb=1/30,setpts=N,settb=AVTB[vc]", graph, StringComparison.Ordinal);
        Assert.Contains("concat=n=5:v=0:a=1", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void Mp4Graph_SoundCleanup_RunsOnTheJoinedSound()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).WithSound(new SoundCleanup(ReduceNoise: true, EvenVolume: true));

        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: true, FfmpegArgumentsBuilder.LIBX264, "out.mp4"));

        Assert.Contains("[ac]" + Mp4Cutter.NOISE_FILTER + "," + Mp4Cutter.EVEN_VOLUME_FILTER, graph, StringComparison.Ordinal);
    }

    [Fact]
    public void SlowMotion_LengthensTheResult_AndMapsTimeBothWays()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(2_000, 4_000, SpeedRange.SLOW_MOTION);

        Assert.Equal(DURATION_MS + 2_000, edits.ResultDurationMs);
        Assert.Equal(0.5, edits.SpeedAt(3_000));
        Assert.Equal(4_000, edits.ToResultMs(3_000));
        Assert.Equal(3_000, edits.ToSourceMs(4_000));
        Assert.Throws<RecordingEditException>(() => edits.SpeedUp(0, 1_000, 3));
    }

    [Fact]
    public void Ramp_StepsInAndOut_EasedBetweenNormalAndItsSpeed_AsOneChange()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(1_000, 9_000, 4, ramp: true);

        var speed = Assert.Single(edits.SpedUp);
        Assert.True(speed.Ramp);
        Assert.Equal((2 * SpeedRange.RAMP_STEPS) + 1, edits.PlayedSpeeds.Count);
        Assert.Equal(4, edits.SpeedAt(5_000));
        var firstStep = edits.SpeedAt(1_010);
        Assert.InRange(firstStep, 1.0001, 1.5);
        Assert.True(edits.PlayedSpeeds.Zip(edits.PlayedSpeeds.Skip(1)).All(pair => pair.First.Range.EndMs == pair.Second.Range.StartMs), "The steps meet.");

        // Ramped, it is longer than a plain jump to 4x, which plays 8 s in 2 s.
        var plain = EditDecisionList.Whole(DURATION_MS).SpeedUp(1_000, 9_000, 4);
        Assert.True(edits.ResultDurationMs > plain.ResultDurationMs);
        Assert.Equal(plain.ResultDurationMs, EditDecisionList.Whole(DURATION_MS).SpeedUp(1_000, 9_000, 4, ramp: true).NormalSpeed(1_000, 9_000).SpeedUp(1_000, 9_000, 4).ResultDurationMs);
    }

    [Fact]
    public void Mp4Graph_SlowAndRampedParts_UseAtempoBelowOne_AndOneSteadyFrameRate()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(1_000, 3_000, SpeedRange.SLOW_MOTION).SpeedUp(4_000, 9_000, 2, ramp: true);

        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: true, FfmpegArgumentsBuilder.LIBX264, "out.mp4"));

        Assert.Contains("round((PREV_INPTS-30000)/0.5)+1", graph, StringComparison.Ordinal);
        Assert.Contains("atempo=0.5", graph, StringComparison.Ordinal);
        Assert.Contains("fps=30", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void Mp4Graph_ZoomAndMarks_ComeAfterTheCrop_AndBeforeTheCaptions()
    {
        var edits = EditDecisionList.Whole(DURATION_MS);
        edits = edits.WithLooks(edits.Looks
            .WithCrop(new PictureRect(0, 0, 0.5, 0.5))
            .WithMark(Mark(MarkShape.Arrow))
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0.1, 0.1, 0.2, 0.2), new TimeRange(1_000, 3_000)))
            .WithCaption(new Caption(Guid.NewGuid(), "Hi", CaptionPlacement.Top, CaptionSize.Small, new TimeRange(0, DURATION_MS))));

        var graph = GraphOf(Mp4Cutter.BuildArguments(
            "in.mp4", edits, hasAudio: false, FfmpegArgumentsBuilder.LIBX264, "out.mp4", null, 240, 320, ["caption.png"], ["mark.png"]));

        var crop = graph.IndexOf("crop=160:120", StringComparison.Ordinal);
        var mark = graph.IndexOf("[2:v]overlay", StringComparison.Ordinal);
        var zoom = graph.IndexOf("perspective=", StringComparison.Ordinal);
        var caption = graph.IndexOf("[1:v]overlay", StringComparison.Ordinal);
        Assert.True(crop >= 0 && crop < mark && mark < zoom && zoom < caption, graph);
        Assert.Contains(":sense=source:eval=frame", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void WithZoom_RefusesTwoAtOnce_ButMovesItsOwn()
    {
        var first = new PictureZoom(Guid.NewGuid(), new PictureRect(0, 0, 0.5, 0.5), new TimeRange(1_000, 3_000));
        var looks = PictureLooks.None.WithZoom(first);

        Assert.Throws<RecordingEditException>(() => looks.WithZoom(new PictureZoom(Guid.NewGuid(), first.Area, new TimeRange(2_000, 4_000))));
        Assert.Single(looks.WithZoom(first with { Shown = new TimeRange(2_000, 5_000) }).Zooms);
        Assert.Equal(2, looks.WithZoom(new PictureZoom(Guid.NewGuid(), first.Area, new TimeRange(3_000, 4_000))).Zooms.Count);
    }

    [Fact]
    public void ZoomTarget_IsASquareInFractions_AroundTheArea_InsideTheFrame()
    {
        var target = PictureLooks.ZoomTarget(new PictureRect(0.8, 0.1, 0.3, 0.1), null);

        Assert.Equal(target.Width, target.Height, 6);
        Assert.True(target.Right <= 1.000001 && target.X >= 0, target.ToString());

        var tiny = PictureLooks.ZoomTarget(new PictureRect(0.5, 0.5, 0.02, 0.02), null);
        Assert.Equal(PictureLooks.MIN_ZOOM_SIDE, tiny.Width, 6);

        var cropped = PictureLooks.ZoomTarget(new PictureRect(0.25, 0.25, 0.25, 0.25), new PictureRect(0, 0, 0.5, 0.5));
        Assert.Equal(new PictureRect(0.5, 0.5, 0.5, 0.5), cropped);
    }

    [Fact]
    public void ZoomWindow_EasesIn_Holds_AndEasesOut()
    {
        var edits = EditDecisionList.Whole(DURATION_MS);
        edits = edits.WithLooks(edits.Looks.WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0.5, 0.5, 0.5, 0.5), new TimeRange(2_000, 6_000))));

        Assert.Null(edits.Looks.ZoomWindowAt(1_000, edits));
        Assert.Null(edits.Looks.ZoomWindowAt(2_000, edits));
        var halfway = edits.Looks.ZoomWindowAt(2_200, edits)!.Value;
        Assert.Equal(0.75, halfway.Width, 3);
        Assert.Equal(new PictureRect(0.5, 0.5, 0.5, 0.5), edits.Looks.ZoomWindowAt(4_000, edits));
        Assert.True(edits.Looks.ZoomWindowAt(5_900, edits)!.Value.Width > 0.5);
        Assert.Null(edits.Looks.ZoomWindowAt(7_000, edits));
    }

    [Fact]
    public void ZoomWindow_OnAPlainCut_IsHeldAcrossIt_InsteadOfPumpingOutAndIn()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(4_000, 5_000);
        edits = edits.WithLooks(edits.Looks
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0, 0, 0.5, 0.5), new TimeRange(1_000, 4_000)))
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0.5, 0.5, 0.5, 0.5), new TimeRange(5_000, 8_000))));

        // Away from the cut each still eases: in from the whole picture, and out to it at the end.
        Assert.Null(edits.Looks.ZoomWindowAt(1_000, edits));
        Assert.Equal(0.75, edits.Looks.ZoomWindowAt(1_200, edits)!.Value.Width, 3);
        Assert.True(edits.Looks.ZoomWindowAt(6_900, edits)!.Value.Width > 0.5);

        // Up to the cut the first is all the way in, and from it the second is.
        Assert.Equal(new PictureRect(0, 0, 0.5, 0.5), edits.Looks.ZoomWindowAt(3_800, edits));
        Assert.Equal(new PictureRect(0, 0, 0.5, 0.5), edits.Looks.ZoomWindowAt(3_999, edits));
        Assert.Equal(new PictureRect(0.5, 0.5, 0.5, 0.5), edits.Looks.ZoomWindowAt(4_000, edits));
        Assert.Equal(new PictureRect(0.5, 0.5, 0.5, 0.5), edits.Looks.ZoomWindowAt(4_150, edits));

        // The save does the same: held from and to the cut's frame, eased at the outer ends.
        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: false, FfmpegArgumentsBuilder.LIBX264, "out.mp4", null, 240, 320));
        Assert.Contains("lt(((on-1)/30)+0.0005,4)", graph, StringComparison.Ordinal);
        Assert.Contains("gte(((on-1)/30)+0.0005,4)", graph, StringComparison.Ordinal);
        Assert.Contains("(((on-1)/30)-1)/0.4", graph, StringComparison.Ordinal);
        Assert.Contains("(7-((on-1)/30))/0.4", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void ZoomWindow_AcrossATransition_StillEasesOutAndIn()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(4_000, 5_000).WithTransitionEverywhere(TransitionKind.Crossfade, 400);
        edits = edits.WithLooks(edits.Looks
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0, 0, 0.5, 0.5), new TimeRange(1_000, 4_000)))
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0.5, 0.5, 0.5, 0.5), new TimeRange(5_000, 8_000))));

        // Both shots share the frame while they blend, under one camera: it eases out of the one and into the other.
        var first = PictureLooks.ZoomTiming(edits.Looks.Zooms[0], edits)!.Value;
        var second = PictureLooks.ZoomTiming(edits.Looks.Zooms[1], edits)!.Value;
        Assert.Equal(PictureLooks.ZOOM_EASE_MS, first.EaseOutMs);
        Assert.Equal(PictureLooks.ZOOM_EASE_MS, second.EaseInMs);
    }

    [Fact]
    public void ZoomWindow_ACloseUpTakingOverWhereAMoveLeftOff_HoldsTheCamera_InsteadOfPumpingOutAndIn()
    {
        // A push in from the whole picture to a corner, then held there: two close-ups that meet in the same framing.
        var close = new PictureRect(0.25, 0.25, 0.5, 0.5);
        var edits = EditDecisionList.Whole(DURATION_MS);
        edits = edits.WithLooks(edits.Looks
            .WithZoom(new PictureZoom(Guid.NewGuid(), PictureRect.Whole, new TimeRange(1_000, 3_000), close))
            .WithZoom(new PictureZoom(Guid.NewGuid(), close, new TimeRange(3_000, 6_000))));

        var push = PictureLooks.ZoomTiming(edits.Looks.Zooms[0], edits)!.Value;
        var hold = PictureLooks.ZoomTiming(edits.Looks.Zooms[1], edits)!.Value;
        Assert.Equal(0, push.EaseOutMs);
        Assert.Equal(0, hold.EaseInMs);
        Assert.Equal(PictureLooks.ZOOM_EASE_MS, hold.EaseOutMs);

        // The window closes in all the way to the hand-over and stays there: never back out to the whole picture.
        var widths = Enumerable.Range(0, 41).Select(step => edits.Looks.ZoomWindowAt(2_000 + (step * 50), edits)?.Width ?? 1).ToList();
        for (var index = 1; index < widths.Count; index++)
        {
            Assert.True(widths[index] <= widths[index - 1] + 1e-9, $"the camera pulled back at {2_000 + (index * 50)} ms: {widths[index - 1]} to {widths[index]}");
        }

        Assert.Equal(0.5, widths[^1], 3);

        // The save carries the camera across the same way: the push off at the hand-over, the hold on from it.
        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: false, FfmpegArgumentsBuilder.LIBX264, "out.mp4", null, 240, 320));
        Assert.Contains("lt(((on-1)/30)+0.0005,3)", graph, StringComparison.Ordinal);
        Assert.Contains("gte(((on-1)/30)+0.0005,3)", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void ZoomWindow_TwoCloseUpsMeetingOnDifferentFramings_StillEaseBetweenThem()
    {
        var edits = EditDecisionList.Whole(DURATION_MS);
        edits = edits.WithLooks(edits.Looks
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0, 0, 0.5, 0.5), new TimeRange(1_000, 3_000)))
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0.5, 0.5, 0.5, 0.5), new TimeRange(3_000, 6_000))));

        Assert.Equal(PictureLooks.ZOOM_EASE_MS, PictureLooks.ZoomTiming(edits.Looks.Zooms[0], edits)!.Value.EaseOutMs);
        Assert.Equal(PictureLooks.ZOOM_EASE_MS, PictureLooks.ZoomTiming(edits.Looks.Zooms[1], edits)!.Value.EaseInMs);
    }

    [Fact]
    public void Painter_Zoom_FillsTheFrameWithTheWindow()
    {
        // Left half white, right half black: zoomed into the top-left quarter, all of it is white.
        using var image = Make((x, _) => x < WIDTH / 2 ? (byte)255 : (byte)0);
        PictureMoment moment = new(PictureLooks.None, 0, 1, ApplyCrop: true, new PictureRect(0, 0, 0.5, 0.5));

        using var drawn = PictureLooksPainter.Apply(image, moment);

        Assert.True(Brightness(drawn, WIDTH - 4, HEIGHT / 2) > 230, "The right edge now shows the left half's white.");
    }

    [Fact]
    public void Painter_Marks_DrawTheirColour_OnlyWhileTheyShow()
    {
        var box = Mark(MarkShape.Box) with { Color = MarkColor.Red, Thickness = MarkThickness.Thick, Shown = new TimeRange(0, 1_000) };
        var looks = PictureLooks.None.WithMark(box);

        using var shown = PictureLooksPainter.Apply(Make((_, _) => 0), new PictureMoment(looks, 500, 1, ApplyCrop: true));
        using var later = PictureLooksPainter.Apply(Make((_, _) => 0), new PictureMoment(looks, 1_500, 1, ApplyCrop: true));

        var (x, y, _, _) = box.Area.ToPixels(WIDTH, HEIGHT, even: false);
        Assert.True(CountRed(shown) > 50, "The red outline is drawn.");
        Assert.True(Pixel(shown, x + 1, y + 20).R > 180, "On the box's left edge.");
        Assert.Equal(0, CountRed(later));
    }

    [Fact]
    public void Painter_Arrow_PointsAtItsTipCorner()
    {
        var arrow = Mark(MarkShape.Arrow) with { Color = MarkColor.Red, Tip = ArrowTip.BottomRight, Thickness = MarkThickness.Thick };

        using var drawn = PictureLooksPainter.Apply(Make((_, _) => 0), new PictureMoment(PictureLooks.None.WithMark(arrow), 0, 1, ApplyCrop: true));

        var (x, y, width, height) = arrow.Area.ToPixels(WIDTH, HEIGHT, even: false);
        Assert.True(RedAround(drawn, x + width - 3, y + height - 3, 4) > 0, "Red at the tip.");
        Assert.True(RedAround(drawn, x + (width / 2), y + (height / 2), 3) > 0, "Red along the line.");
        Assert.Equal(0, RedAround(drawn, x + width - 2, y + 2, 2));
    }

    [Fact]
    public void Nxrec_SpedUpPart_IsRetimed_AndThinnedOut()
    {
        using var source = OpenSource(() => Make((_, _) => 128), 100);
        var edits = EditDecisionList.Whole(10_000).SpeedUp(2_000, 6_000, 8);

        var (result, output) = Cut(source, edits);

        using (output)
        {
            Assert.Equal(6_500, result.DurationMs);
            var times = output.Frames.Select(frame => frame.TimestampMs).ToList();
            Assert.Equal(times.Order(), times);
            Assert.Equal(times.Count, times.Distinct().Count());
            var inside = times.Count(time => time >= 2_000 && time < 2_500);
            Assert.InRange(inside, 15, 32);
            Assert.Contains(3_000, times);
        }
    }

    [Fact]
    public void Nxrec_Zoom_IsBaked_AndEasesOnAStillPicture()
    {
        using var source = OpenSource(() => Make((x, _) => x < WIDTH / 2 ? (byte)255 : (byte)0), 1, [0]);
        var edits = EditDecisionList.Whole(1_000 * 10);
        edits = edits.WithLooks(edits.Looks.WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0, 0, 0.5, 0.5), new TimeRange(2_000, 6_000))));

        var (_, output) = Cut(source, edits);

        using (output)
        {
            var times = output.Frames.Select(frame => frame.TimestampMs).ToList();
            Assert.True(times.Count(time => time >= 2_000 && time <= 2_400) >= 10, "Frames written through the easing in.");
            var held = times.FindIndex(time => time >= 3_000);
            using var decoded = new SkiaImageCodec().Decode(output.ReadFramePayload(held - 1));
            Assert.True(Brightness(decoded, WIDTH - 4, HEIGHT / 2) > 230, "Zoomed in, the white half fills the picture.");
        }
    }

    [Fact]
    public void Nxrec_Marks_AreBakedWhileTheyShow()
    {
        using var source = OpenSource(() => Make((_, _) => 0), 100);
        var edits = EditDecisionList.Whole(10_000);
        var mark = Mark(MarkShape.Box) with { Color = MarkColor.Red, Thickness = MarkThickness.Thick, Shown = new TimeRange(1_000, 2_000) };
        edits = edits.WithLooks(edits.Looks.WithMark(mark));

        var (_, output) = Cut(source, edits);

        using (output)
        {
            using var during = new SkiaImageCodec().Decode(output.ReadFramePayload(output.FindFrameIndexAt(1_500)));
            using var after = new SkiaImageCodec().Decode(output.ReadFramePayload(output.FindFrameIndexAt(2_500)));
            Assert.True(CountRed(during) > 50);
            Assert.Equal(0, CountRed(after));
        }
    }

    private static PictureMark Mark(MarkShape shape) =>
        new(Guid.NewGuid(), shape, new PictureRect(0.25, 0.25, 0.5, 0.5), ArrowTip.TopRight, MarkColor.Yellow, MarkThickness.Medium, new TimeRange(0, DURATION_MS));

    private static string GraphOf(IReadOnlyList<string> arguments) => arguments[arguments.ToList().IndexOf("-filter_complex") + 1];

    private static DecodedImage Make(Func<int, int, byte> grey)
    {
        var stride = WIDTH * 4;
        var buffer = DecodedImage.RentBuffer(stride * HEIGHT);
        for (var y = 0; y < HEIGHT; y++)
        {
            for (var x = 0; x < WIDTH; x++)
            {
                var value = grey(x, y);
                var at = (y * stride) + (x * 4);
                buffer[at] = value;
                buffer[at + 1] = value;
                buffer[at + 2] = value;
                buffer[at + 3] = 255;
            }
        }

        return new DecodedImage(WIDTH, HEIGHT, stride, buffer, stride * HEIGHT);
    }

    private static (int B, int G, int R) Pixel(DecodedImage image, int x, int y)
    {
        var at = (y * image.Stride) + (x * 4);
        return (image.Bgra[at], image.Bgra[at + 1], image.Bgra[at + 2]);
    }

    private static double Brightness(DecodedImage image, int x, int y)
    {
        var (b, g, r) = Pixel(image, x, y);
        return (b + g + r) / 3d;
    }

    private static bool IsRed((int B, int G, int R) pixel) => pixel.R > 180 && pixel.G < 110 && pixel.B < 110;

    private static int CountRed(DecodedImage image)
    {
        var count = 0;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                count += IsRed(Pixel(image, x, y)) ? 1 : 0;
            }
        }

        return count;
    }

    private static int RedAround(DecodedImage image, int centreX, int centreY, int reach)
    {
        var count = 0;
        for (var y = Math.Max(0, centreY - reach); y <= Math.Min(image.Height - 1, centreY + reach); y++)
        {
            for (var x = Math.Max(0, centreX - reach); x <= Math.Min(image.Width - 1, centreX + reach); x++)
            {
                count += IsRed(Pixel(image, x, y)) ? 1 : 0;
            }
        }

        return count;
    }

    /// <summary>A lossless recording of <paramref name="picture"/>, a frame every <paramref name="frames"/>th of 10 s, or at the times given.</summary>
    private static RecordingReader OpenSource(Func<DecodedImage> picture, int frames, IReadOnlyList<int>? timestamps = null)
    {
        SkiaImageCodec codec = new();
        MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, WIDTH, HEIGHT, RecordingCodec.Png, DateTime.UtcNow, leaveOpen: true))
        {
            using var image = picture();
            var png = codec.EncodePng(image.Bgra.AsSpan(0, image.PixelByteLength), WIDTH, HEIGHT, image.Stride, 0);
            foreach (var timestamp in timestamps ?? [.. Enumerable.Range(0, frames).Select(index => index * FRAME_SPACING_MS)])
            {
                writer.WriteFrame(timestamp, png);
            }

            writer.Complete((int)DURATION_MS);
        }

        stream.Position = 0;
        return RecordingReader.Open(stream);
    }

    [Fact]
    public void CameraGlide_TakesInAMarkDrawnInIt_SoItIsNeverCutInHalf()
    {
        var zoom = new PictureZoom(Guid.NewGuid(), new PictureRect(0.1, 0.1, 0.3, 0.3), new TimeRange(0, 4_000), new PictureRect(0.5, 0.1, 0.3, 0.3));
        var inShot = new PictureMark(Guid.NewGuid(), MarkShape.Box, new PictureRect(0.35, 0.15, 0.25, 0.1), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium, new TimeRange(1_000, 3_000));
        var elsewhere = new PictureMark(Guid.NewGuid(), MarkShape.Box, new PictureRect(0.1, 0.85, 0.1, 0.1), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium, new TimeRange(1_000, 3_000));
        var edits = EditDecisionList.Whole(4_000);
        edits = edits.WithLooks(edits.Looks.WithZoom(zoom).WithMark(inShot).WithMark(elsewhere));

        var framed = edits.Looks.Framing(zoom);

        Assert.True(framed.Area.Right >= inShot.Area.Right && framed.EndArea!.Value.X <= inShot.Area.X, $"{framed}");
        Assert.True(framed.Area.Bottom < elsewhere.Area.Y, $"{framed}");

        // Every moment of the glide shows the whole mark.
        for (long at = 1_000; at <= 3_000; at += 100)
        {
            var window = edits.Looks.ZoomWindowAt(at, edits)!.Value;
            Assert.True(window.X <= inShot.Area.X && window.Right >= inShot.Area.Right, $"At {at} ms the shot {window} cuts the mark.");
        }
    }
    private static (NxrecCutResult Result, RecordingReader Output) Cut(RecordingReader source, EditDecisionList edits)
    {
        MemoryStream destination = new();
        var result = NxrecCutter.Cut(source, edits, destination, null, CancellationToken.None);
        destination.Position = 0;
        return (result, RecordingReader.Open(destination));
    }
}
