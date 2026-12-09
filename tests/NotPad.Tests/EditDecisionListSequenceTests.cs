using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The edit's questions a timeline in result time asks of it: each part's pieces and where it plays, the source behind
/// a stretch of the result, what was removed next to a part, the stretch that plays straight on around a moment, and
/// voice-overs kept in step with the picture after a change.
/// </summary>
public sealed class EditDecisionListSequenceTests
{
    private const long DURATION_MS = 10_000;

    [Fact]
    public void PartPieces_CutsThePiecesAtEveryPart_InPlayOrder()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(5_000).SpeedUp(4_000, 6_000, 2).MovePart(new TimeRange(5_000, DURATION_MS), 0);

        var parts = edits.PartPieces();

        Assert.Equal([new TimeRange(5_000, DURATION_MS), new TimeRange(0, 5_000)], parts.Select(part => part.Part));
        Assert.All(parts, part => Assert.All(part.Pieces, piece => Assert.True(part.Part.Contains(piece.Source.StartMs))));
        Assert.Equal(new TimeRange(5_000, DURATION_MS).LengthMs, parts[0].Pieces.Sum(piece => piece.Source.LengthMs));
        Assert.Equal(new TimeRange(0, 4_500), edits.ResultRangeOfPart(new TimeRange(5_000, DURATION_MS)));
        Assert.Equal(new TimeRange(4_500, 9_000), edits.ResultRangeOfPart(new TimeRange(0, 5_000)));
        Assert.Null(edits.ResultRangeOfPart(new TimeRange(1, 2)));
    }

    [Fact]
    public void SourceRangesOf_AStretchOfTheResult_IsWhatPlaysThere_JoinedWhereItFollowsOn()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(3_000, 5_000).Split(7_000);

        Assert.Equal([new TimeRange(2_000, 3_000), new TimeRange(5_000, 8_000)], edits.SourceRangesOf(new TimeRange(2_000, 6_000)));
        Assert.Empty(edits.SourceRangesOf(new TimeRange(8_000, 9_000)));
    }

    [Fact]
    public void RemovedNextToAPart_IsThatStretch_OnlyWithinItsOwnRecordingOrClip()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(0, 1_000).Cut(8_000, DURATION_MS).WithClip(Guid.NewGuid(), "Clip", "clip.mp4", ClipKind.Video, 2_000);

        Assert.Equal(new TimeRange(0, 1_000), edits.RemovedBefore(new TimeRange(1_000, 8_000)));
        Assert.Equal(new TimeRange(8_000, DURATION_MS), edits.RemovedAfter(new TimeRange(1_000, 8_000)));
        Assert.Null(edits.RemovedBefore(new TimeRange(DURATION_MS, DURATION_MS + 2_000)));
        Assert.Null(edits.RemovedAfter(new TimeRange(DURATION_MS, DURATION_MS + 2_000)));
    }

    [Fact]
    public void PartIndexAtResult_FindsThePartPlayingThen()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(3_000).Split(6_000);

        Assert.Equal([0, 0, 1, 2, 2], new long[] { 0, 2_999, 3_000, 6_000, DURATION_MS - 1 }.Select(edits.PartIndexAtResult));
    }

    [Fact]
    public void ContiguousResultAround_IsTheStretchThatPlaysStraightOn_SplitsIncluded_CutsNot()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(3_000, 5_000).Split(7_000);

        Assert.Equal(new TimeRange(0, 3_000), edits.ContiguousResultAround(1_000));
        Assert.Equal(new TimeRange(3_000, 8_000), edits.ContiguousResultAround(3_000));
        Assert.Equal(new TimeRange(3_000, 8_000), edits.ContiguousResultAround(7_500));
        Assert.Equal(new TimeRange(3_000, 8_000), edits.ContiguousResultAround(99_000));
    }

    [Fact]
    public void ContiguousResultAround_EndsAtAMovedPart()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(5_000).MovePart(new TimeRange(5_000, DURATION_MS), 0);

        Assert.Equal(new TimeRange(0, 5_000), edits.ContiguousResultAround(4_999));
        Assert.Equal(new TimeRange(5_000, DURATION_MS), edits.ContiguousResultAround(5_000));
    }

    [Fact]
    public void SourceInStretch_StopsAtTheStretchsEnds_NeverCrossingTheCut()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(3_000, 5_000);

        Assert.Equal(3_000, edits.SourceInStretch(1_000, 3_000));
        Assert.Equal(3_000, edits.SourceInStretch(1_000, 6_000));
        Assert.Equal(0, edits.SourceInStretch(1_000, -50));
        Assert.Equal(5_000, edits.SourceInStretch(4_000, 3_000));
        Assert.Equal(6_000, edits.SourceInStretch(4_000, 4_000));
    }

    [Fact]
    public void VoicesKeptInStep_MoveUpAfterACut_StayBeforeIt_AndGoWhereTheResultCarriesOn()
    {
        var before = EditDecisionList.Whole(DURATION_MS)
            .WithVoice(Voice(1_000))
            .WithVoice(Voice(4_000))
            .WithVoice(Voice(7_000));

        var after = before.Cut(3_000, 5_000).WithVoicesKeptInStep(before, 3_000);

        Assert.Equal([1_000L, 3_000L, 5_000L], after.Voices.Select(voice => voice.AtResultMs).Order());
    }

    [Fact]
    public void VoicesKeptInStep_GoWithAMovedPart()
    {
        var before = EditDecisionList.Whole(DURATION_MS).Split(5_000).WithVoice(Voice(6_000)).WithVoice(Voice(1_000));

        var after = before.MovePart(new TimeRange(5_000, DURATION_MS), 0).WithVoicesKeptInStep(before, 0);

        Assert.Equal([1_000L, 6_000L], after.Voices.Select(voice => voice.AtResultMs).Order());
        Assert.Equal(1_000, after.Voices.Single(voice => voice.Name == "6000").AtResultMs);
    }

    [Fact]
    public void VoicesKeptInStep_WithNothingToMove_IsTheSameEdit()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).WithVoice(Voice(1_000));

        Assert.Same(edits, edits.WithVoicesKeptInStep(edits, 0));
    }

    private static VoiceOver Voice(long atMs) => new(Guid.NewGuid(), "voice.wav", atMs.ToString(System.Globalization.CultureInfo.InvariantCulture), 500, atMs);

    [Fact]
    public void ExtendAndRestore_UpToTheNextPart_KeepAMovedOrder()
    {
        var moved = EditDecisionList.Whole(DURATION_MS).Cut(3_000, 5_000).MovePart(new TimeRange(5_000, DURATION_MS), 0);

        var extended = moved.Extend(new TimeRange(0, 3_000), 3_000, 5_000);
        Assert.Equal([new TimeRange(5_000, DURATION_MS), new TimeRange(0, 5_000)], extended.PartOrder);

        var restored = moved.Restore(3_000, 5_000);
        Assert.Equal([new TimeRange(5_000, DURATION_MS), new TimeRange(0, 3_000), new TimeRange(3_000, 5_000)], restored.PartOrder);

        // In recorded order a restore still joins the parts either side into one.
        Assert.Equal([new TimeRange(0, DURATION_MS)], EditDecisionList.Whole(DURATION_MS).Cut(3_000, 5_000).Restore(3_000, 5_000).Segments);
    }
}
