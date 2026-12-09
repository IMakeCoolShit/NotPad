using System.Diagnostics;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The edit laid out as a major editor's tracks in result time: V1 parts touching with the cut material gone, A1 under
/// them, looks in pieces where a cut or a move splits them, music across the whole result, voices where they are
/// spoken, aims as keyframes, rows where clips overlap, and the snap points.
/// </summary>
public sealed class SequenceLayoutTests
{
    private const long DURATION_MS = 10_000;
    private const string NAME = "Demo";

    private static readonly SequenceLayoutOptions _options = new(NAME, []);

    [Fact]
    public void Whole_IsOnePartAndItsSound_OverTheWholeResult()
    {
        var layout = SequenceLayout.Build(EditDecisionList.Whole(DURATION_MS), _options);

        Assert.Equal(DURATION_MS, layout.DurationMs);
        var part = Assert.Single(layout.ItemsOn(SequenceTrackKind.Video));
        Assert.Equal(new TimeRange(0, DURATION_MS), part.Result);
        Assert.Equal(NAME, part.Label);
        var sound = Assert.Single(layout.ItemsOn(SequenceTrackKind.RecordingSound));
        Assert.Equal(part.Result, sound.Result);
        Assert.NotEqual(part.Id, sound.Id);
        Assert.Empty(layout.Cuts);
        Assert.Empty(layout.ItemsOn(SequenceTrackKind.Music));
        Assert.Equal(1, layout.RowsOn(SequenceTrackKind.Text));
    }

    [Fact]
    public void Empty_HasNothing_AndOneRowEach()
    {
        foreach (var track in Enum.GetValues<SequenceTrackKind>())
        {
            Assert.Empty(SequenceLayout.Empty.ItemsOn(track));
            Assert.Equal(1, SequenceLayout.Empty.RowsOn(track));
        }
    }

    [Fact]
    public void Cut_ClosesUp_PartsTouchAtTheCut_AndKnowWhatWasRemovedNextToThem()
    {
        var layout = SequenceLayout.Build(EditDecisionList.Whole(DURATION_MS).Cut(3_000, 5_000), _options);

        Assert.Equal(8_000, layout.DurationMs);
        var parts = layout.ItemsOn(SequenceTrackKind.Video);
        Assert.Equal([new TimeRange(0, 3_000), new TimeRange(3_000, 8_000)], parts.Select(item => item.Result));
        Assert.Equal(new TimeRange(3_000, 5_000), parts[0].Part!.RemovedAfter);
        Assert.Equal(new TimeRange(3_000, 5_000), parts[1].Part!.RemovedBefore);
        Assert.Null(parts[0].Part!.RemovedBefore);
        var cut = Assert.Single(layout.Cuts);
        Assert.Equal((3_000L, 5_000L, true, false), (cut.AtResultMs, cut.JoinSourceMs, cut.IsJoin, cut.IsSplitOnly));
        Assert.Equal(6_000, parts[1].Part!.ToSourceMs(4_000));
    }

    [Fact]
    public void Split_IsACutThatCanTakeATransition()
    {
        var split = EditDecisionList.Whole(DURATION_MS).Split(4_000);
        var cut = Assert.Single(SequenceLayout.Build(split, _options).Cuts);
        Assert.True(cut.IsSplitOnly);
        Assert.True(cut.IsJoin);
        Assert.Null(cut.Transition);

        var layout = SequenceLayout.Build(split.WithTransition(4_000, TransitionKind.Crossfade, 1_000), _options);

        var crossfade = Assert.Single(layout.Cuts);
        Assert.Equal(TransitionKind.Crossfade, crossfade.Transition?.Kind);
        var parts = layout.ItemsOn(SequenceTrackKind.Video);
        Assert.Equal(parts[0].Result.EndMs, parts[1].Result.StartMs);
        Assert.Equal(crossfade.AtResultMs, parts[1].Result.StartMs);
        Assert.Equal(layout.DurationMs, parts[1].Result.EndMs);
    }

    [Fact]
    public void Transitions_OverlappingTheParts_StillLeaveV1Touching_AndEndAtTheResultsEnd()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(2_000, 3_000).Cut(6_000, 7_000)
            .WithTransitionEverywhere(TransitionKind.DipToBlack, 1_500);

        var layout = SequenceLayout.Build(edits, _options);

        Assert.Equal(2, layout.Cuts.Count);
        Assert.All(layout.Cuts, cut => Assert.Equal(TransitionKind.DipToBlack, cut.Transition?.Kind));
        var parts = layout.ItemsOn(SequenceTrackKind.Video);
        Assert.Equal(0, parts[0].Result.StartMs);
        Assert.Equal(parts[0].Result.EndMs, parts[1].Result.StartMs);
        Assert.Equal(parts[1].Result.EndMs, parts[2].Result.StartMs);
        Assert.Equal(edits.ResultDurationMs, parts[2].Result.EndMs);
    }

    [Fact]
    public void ReorderedParts_PlayInTheirNewOrder_AndSayTheyWereMoved()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(5_000).MovePart(new TimeRange(5_000, DURATION_MS), 0);

        var parts = SequenceLayout.Build(edits, _options).ItemsOn(SequenceTrackKind.Video);

        Assert.Equal([new TimeRange(5_000, DURATION_MS), new TimeRange(0, 5_000)], parts.Select(item => item.Part!.Source));
        Assert.Equal([new TimeRange(0, 5_000), new TimeRange(5_000, DURATION_MS)], parts.Select(item => item.Result));
        Assert.Contains(parts, item => item.Part!.IsMoved);
        Assert.Equal(1, parts[1].Part!.Place);
    }

    [Fact]
    public void Clips_AreParts_NamedForTheirClip_AndNeverBringBackTheRecording()
    {
        var id = Guid.NewGuid();
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(8_000, DURATION_MS).WithClip(id, "Intro", "intro.mp4", ClipKind.Video, 2_000).Cut(10_000, 10_500);

        var parts = SequenceLayout.Build(edits, _options).ItemsOn(SequenceTrackKind.Video);

        Assert.Equal(2, parts.Count);
        Assert.Equal(("Intro", (Guid?)id, (ClipKind?)ClipKind.Video), (parts[1].Label, parts[1].Part!.ClipId, parts[1].Part!.Kind));
        Assert.Equal(new TimeRange(10_000, 10_500), parts[1].Part!.RemovedBefore);
        Assert.Equal(new TimeRange(8_000, DURATION_MS), parts[0].Part!.RemovedAfter);
        Assert.Null(parts[0].Part!.ClipId);
    }

    [Fact]
    public void Speed_ShortensThePart_AndItsMomentsMapThroughIt()
    {
        var layout = SequenceLayout.Build(EditDecisionList.Whole(DURATION_MS).SpeedUp(0, 4_000, 2), _options);

        Assert.Equal(8_000, layout.DurationMs);
        var part = Assert.Single(layout.ItemsOn(SequenceTrackKind.Video)).Part!;
        Assert.True(part.IsSpedUp);
        Assert.Equal(2_000, part.ToSourceMs(1_000));
        Assert.Equal(6_000, part.ToSourceMs(4_000));
        Assert.Equal(2_000, part.ToResultMs(4_000), 3);
    }

    [Fact]
    public void SpeedRamp_StaysOnePart_WhoseMomentsGoOnInOrder()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).SpeedUp(2_000, 6_000, 4, ramp: true);

        var part = Assert.Single(SequenceLayout.Build(edits, _options).ItemsOn(SequenceTrackKind.Video)).Part!;

        Assert.True(edits.ResultDurationMs < DURATION_MS);
        var last = -1L;
        for (var resultMs = 0; resultMs < edits.ResultDurationMs; resultMs += 50)
        {
            var sourceMs = part.ToSourceMs(resultMs);
            Assert.True(sourceMs >= last, $"{resultMs}: {sourceMs} < {last}");
            last = sourceMs;
        }
    }

    [Fact]
    public void Caption_AcrossACut_IsTwoPiecesWithOneId()
    {
        var id = Guid.NewGuid();
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(3_000, 5_000);
        edits = edits.WithLooks(edits.Looks.WithCaption(Caption(id, 2_000, 6_000)));

        var items = SequenceLayout.Build(edits, _options).ItemsOn(SequenceTrackKind.Text);

        Assert.Equal([new TimeRange(2_000, 3_000), new TimeRange(3_000, 4_000)], items.Select(item => item.Result));
        Assert.All(items, item => Assert.Equal(id, item.Id));
        Assert.Equal([0, 1], items.Select(item => item.Fragment));
    }

    [Fact]
    public void Caption_AcrossReorderedParts_ShowsWhereEachPiecePlays()
    {
        var id = Guid.NewGuid();
        var edits = EditDecisionList.Whole(DURATION_MS).Split(5_000);
        edits = edits.WithLooks(edits.Looks.WithCaption(Caption(id, 4_000, 6_000))).MovePart(new TimeRange(5_000, DURATION_MS), 0);

        var layout = SequenceLayout.Build(edits, _options);

        var items = layout.ItemsOn(SequenceTrackKind.Text);
        Assert.Equal([new TimeRange(0, 1_000), new TimeRange(9_000, DURATION_MS)], items.Select(item => item.Result).Order(Comparer<TimeRange>.Create((one, other) => one.StartMs.CompareTo(other.StartMs))));
        Assert.Equal(items[0], layout.Find(id));
    }

    [Fact]
    public void Looks_GoOnTheirTracks_WithTheirLabels_AndCardsAreCards()
    {
        var edits = EditDecisionList.Whole(DURATION_MS);
        var looks = edits.Looks
            .WithCaption(Caption(Guid.NewGuid(), 0, 1_000) with { Card = CaptionCard.Solid })
            .WithHidden(new HiddenArea(Guid.NewGuid(), new PictureRect(0, 0, 0.5, 0.5), HideStyle.Solid, new TimeRange(1_000, 2_000)))
            .WithMark(new PictureMark(Guid.NewGuid(), MarkShape.Arrow, new PictureRect(0, 0, 0.5, 0.5), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Thick, new TimeRange(2_000, 3_000)))
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0, 0, 0.5, 0.5), new TimeRange(3_000, 4_000)));

        var layout = SequenceLayout.Build(edits.WithLooks(looks), _options);

        Assert.Equal(SequenceItemKind.Card, Assert.Single(layout.ItemsOn(SequenceTrackKind.Text)).Kind);
        Assert.Equal(
            [(SequenceItemKind.HiddenArea, SequenceLayout.BLACK_BOX_LABEL), (SequenceItemKind.Arrow, SequenceLayout.ARROW_LABEL), (SequenceItemKind.Zoom, SequenceLayout.ZOOM_LABEL)],
            layout.ItemsOn(SequenceTrackKind.Effects).Select(item => (item.Kind, item.Label)));
        Assert.Equal(1, layout.RowsOn(SequenceTrackKind.Effects));
    }

    [Fact]
    public void OverlappingLooks_PackIntoRows()
    {
        var edits = EditDecisionList.Whole(DURATION_MS);
        var looks = edits.Looks
            .WithCaption(Caption(Guid.NewGuid(), 0, 4_000))
            .WithCaption(Caption(Guid.NewGuid(), 1_000, 3_000))
            .WithCaption(Caption(Guid.NewGuid(), 2_000, 5_000))
            .WithCaption(Caption(Guid.NewGuid(), 4_000, 6_000));

        var layout = SequenceLayout.Build(edits.WithLooks(looks), _options);

        Assert.Equal(3, layout.RowsOn(SequenceTrackKind.Text));
        var items = layout.ItemsOn(SequenceTrackKind.Text);
        foreach (var item in items)
        {
            Assert.DoesNotContain(items, other => other != item && other.Row == item.Row && other.Result.StartMs < item.Result.EndMs && item.Result.StartMs < other.Result.EndMs);
        }

        Assert.Equal(0, items.Single(item => item.Result.StartMs == 4_000).Row);
        Assert.NotNull(layout.ItemAt(SequenceTrackKind.Text, 2, 2_500));
        Assert.Null(layout.ItemAt(SequenceTrackKind.Text, 2, 5_500));
    }

    [Fact]
    public void Aims_InRemovedParts_AreLeftOut()
    {
        var edits = EditDecisionList.Whole(DURATION_MS);
        var kept = Guid.NewGuid();
        edits = edits.WithLooks(edits.Looks.WithAim(new FrameAim(Guid.NewGuid(), 4_000, 0.2)).WithAim(new FrameAim(kept, 8_000, 0.8))).Cut(3_000, 5_000);

        var keyframe = Assert.Single(SequenceLayout.Build(edits, _options).Keyframes);

        Assert.Equal((kept, 6_000L, 0.8), (keyframe.AimId, keyframe.AtResultMs, keyframe.X));
    }

    [Fact]
    public void Music_RunsUnderTheWholeResult_WithItsLoopSeams()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).WithMusic(new BackgroundMusic("song.mp3", "Song", 3_000, Volume: 0.5));

        var layout = SequenceLayout.Build(edits, _options);

        var music = Assert.Single(layout.ItemsOn(SequenceTrackKind.Music));
        Assert.Equal((SequenceLayout.MusicId, new TimeRange(0, DURATION_MS), "Song", 0.5), (music.Id, music.Result, music.Label, music.Gain));
        Assert.Equal([3_000L, 6_000L, 9_000L], layout.LoopSeamsMs);
    }

    [Fact]
    public void Voices_ShowWhereTheyAreSpoken_InRowsWhenTheyOverlap()
    {
        var first = new VoiceOver(Guid.NewGuid(), "a.wav", "Intro", 2_000, 1_000);
        var second = new VoiceOver(Guid.NewGuid(), "b.wav", "Outro", 2_000, 2_000, Volume: 1.5);
        var edits = EditDecisionList.Whole(DURATION_MS).WithVoice(first).WithVoice(second);

        var layout = SequenceLayout.Build(edits, _options);

        Assert.Equal(2, layout.RowsOn(SequenceTrackKind.Voice));
        Assert.Equal(new TimeRange(1_000, 3_000), layout.Find(first.Id)!.Result);
        Assert.Equal((1, 1.5), (layout.Find(second.Id)!.Row, layout.Find(second.Id)!.Gain));
    }

    [Fact]
    public void SnapPoints_HoldTheEnds_TheCuts_ClipEdges_Keyframes_AndTheMarks()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(3_000, 5_000);
        edits = edits.WithLooks(edits.Looks.WithCaption(Caption(Guid.NewGuid(), 6_000, 7_000)).WithAim(new FrameAim(Guid.NewGuid(), 9_000, 0.5)));

        var points = SequenceLayout.Build(edits, new SequenceLayoutOptions(NAME, [], [1_000])).SnapPointsMs;

        foreach (var expected in new long[] { 0, 1_000, 3_000, 4_000, 5_000, 7_000, 8_000 })
        {
            Assert.Contains(expected, points);
        }

        Assert.Equal(points.Order().Distinct(), points);
    }

    [Fact]
    public void Ids_StayTheSameAcrossBuilds_AndDifferForPictureAndSound()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(4_000);

        var first = SequenceLayout.Build(edits, _options);
        var again = SequenceLayout.Build(edits.Cut(8_000, 9_000), _options);

        Assert.Equal(first.ItemsOn(SequenceTrackKind.Video)[0].Id, again.ItemsOn(SequenceTrackKind.Video)[0].Id);
        Assert.Equal(SequenceLayout.PartId(new TimeRange(0, 4_000)), first.ItemsOn(SequenceTrackKind.Video)[0].Id);
        Assert.NotEqual(SequenceLayout.PartId(new TimeRange(0, 4_000)), SequenceLayout.SoundId(new TimeRange(0, 4_000)));
        Assert.NotEqual(SequenceLayout.PartId(new TimeRange(0, 4_000)), SequenceLayout.PartId(new TimeRange(4_000, DURATION_MS)));
    }

    [Fact]
    public void Build_AThousandParts_TakesUnderFiftyMilliseconds()
    {
        const int parts = 1_000;
        var edits = EditDecisionList.Whole(parts * 1_000L);
        for (var index = 1; index < parts; index++)
        {
            edits = edits.Split(index * 1_000L);
        }

        edits = edits.MovePart(new TimeRange(0, 1_000), parts - 1);
        SequenceLayout.Build(edits, _options);

        var best = long.MaxValue;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var clock = Stopwatch.StartNew();
            var layout = SequenceLayout.Build(edits.Cut(500_000 + attempt, 500_100), _options);
            best = Math.Min(best, clock.ElapsedMilliseconds);
            Assert.InRange(layout.ItemsOn(SequenceTrackKind.Video).Count, parts, parts + 1);
        }

        Assert.True(best < 50, $"Build took {best} ms");
    }

    private static Caption Caption(Guid id, long startMs, long endMs) =>
        new(id, "Words", CaptionPlacement.Bottom, CaptionSize.Medium, new TimeRange(startMs, endMs));
}
