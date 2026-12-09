using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>The recording editor's edit as data: which source ranges are kept, and how source and result time map.</summary>
/// <remarks>
/// Saving and playback are pure functions of this list, so an off-by-one here becomes a frame too many or a jump in
/// the saved recording. Every operation is checked by the exact ranges it leaves, not just the total length.
/// </remarks>
public sealed class EditDecisionListTests
{
    private const long DURATION_MS = 10_000;

    [Fact]
    public void Whole_IsUnchangedAndFullLength()
    {
        var edits = EditDecisionList.Whole(DURATION_MS);

        Assert.True(edits.IsUnchanged);
        Assert.Equal(DURATION_MS, edits.ResultDurationMs);
        Assert.Equal([new TimeRange(0, DURATION_MS)], edits.Kept);
    }

    [Fact]
    public void Whole_NonPositiveDuration_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => EditDecisionList.Whole(0));

    [Fact]
    public void Trim_KeepsOnlyTheSpan()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Trim(1_000, 4_000);

        Assert.Equal([new TimeRange(1_000, 4_000)], edits.Kept);
        Assert.Equal(3_000, edits.ResultDurationMs);
        Assert.False(edits.IsUnchanged);
    }

    [Fact]
    public void Reframe_Inward_TrimsTheOuterEndsAndKeepsTheCutsBetween()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(4_000, 6_000).Reframe(1_000, 9_000);

        Assert.Equal([new TimeRange(1_000, 4_000), new TimeRange(6_000, 9_000)], edits.Kept);
    }

    [Fact]
    public void Reframe_Outward_BringsBackWhatWasTrimmed()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Trim(2_000, 8_000).Cut(4_000, 5_000).Reframe(500, DURATION_MS);

        Assert.Equal([new TimeRange(500, 4_000), new TimeRange(5_000, DURATION_MS)], edits.Kept);
    }

    [Fact]
    public void Reframe_StartIntoACut_StopsAtTheNextKeptPart()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(3_000, 6_000).Reframe(4_000, DURATION_MS);

        Assert.Equal([new TimeRange(6_000, DURATION_MS)], edits.Kept);
    }

    [Fact]
    public void Reframe_PastEverythingKept_Throws()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Trim(0, 4_000);

        Assert.Throws<RecordingEditException>(() => edits.Reframe(5_000, 9_000));
    }

    [Fact]
    public void Cut_Middle_SplitsIntoTwoRanges()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(2_000, 5_000);

        Assert.Equal([new TimeRange(0, 2_000), new TimeRange(5_000, DURATION_MS)], edits.Kept);
        Assert.Equal(7_000, edits.ResultDurationMs);
    }

    [Fact]
    public void Cut_AcrossTwoRanges_ShrinksBoth()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(2_000, 5_000).Cut(1_000, 6_000);

        Assert.Equal([new TimeRange(0, 1_000), new TimeRange(6_000, DURATION_MS)], edits.Kept);
    }

    [Fact]
    public void Cut_TouchingEdges_RemovesWholeRange()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(2_000, 5_000).Cut(5_000, 7_000).Cut(0, 2_000);

        Assert.Equal([new TimeRange(7_000, DURATION_MS)], edits.Kept);
    }

    [Fact]
    public void Cut_Everything_Throws()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(0, 4_000);

        var error = Assert.Throws<RecordingEditException>(() => edits.Cut(3_000, DURATION_MS));
        Assert.Equal(EditDecisionList.NOTHING_LEFT_MESSAGE, error.Message);
    }

    [Fact]
    public void Trim_InsideACut_Throws()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(2_000, 5_000);

        Assert.Throws<RecordingEditException>(() => edits.Trim(3_000, 4_000));
    }

    [Fact]
    public void Trim_ThenCut_ResultDurationIsTheSum()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Trim(1_000, 9_000).Cut(4_000, 6_000);

        Assert.Equal([new TimeRange(1_000, 4_000), new TimeRange(6_000, 9_000)], edits.Kept);
        Assert.Equal(6_000, edits.ResultDurationMs);
    }

    [Fact]
    public void Trim_AcrossACut_KeepsBothSides()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(4_000, 6_000).Trim(3_000, 8_000);

        Assert.Equal([new TimeRange(3_000, 4_000), new TimeRange(6_000, 8_000)], edits.Kept);
    }

    [Fact]
    public void ZeroLengthRequest_ReturnsTheSameList()
    {
        var edits = EditDecisionList.Whole(DURATION_MS);

        Assert.Same(edits, edits.Cut(3_000, 3_000));
        Assert.Same(edits, edits.Trim(3_000, 3_000));
    }

    [Fact]
    public void ReversedArguments_AreSwapped() =>
        Assert.Equal(
            EditDecisionList.Whole(DURATION_MS).Cut(2_000, 5_000).Kept,
            EditDecisionList.Whole(DURATION_MS).Cut(5_000, 2_000).Kept);

    [Fact]
    public void OutOfRange_IsClamped()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(-500, 1_000).Cut(9_000, 20_000);

        Assert.Equal([new TimeRange(1_000, 9_000)], edits.Kept);
    }

    [Fact]
    public void ToResultMs_InsideCut_IsNull() =>
        Assert.Null(EditDecisionList.Whole(DURATION_MS).Cut(2_000, 5_000).ToResultMs(3_000));

    [Fact]
    public void ToResultMs_AfterCut_SubtractsRemovedLength()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(2_000, 5_000);

        Assert.Equal(1_500, edits.ToResultMs(1_500));
        Assert.Equal(2_000, edits.ToResultMs(5_000));
        Assert.Equal(3_000, edits.ToResultMs(6_000));
        Assert.Null(edits.ToResultMs(DURATION_MS));
    }

    [Fact]
    public void ToSourceMs_RoundTrips()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Trim(500, 9_500).Cut(2_000, 5_000);

        foreach (var source in new long[] { 500, 1_999, 5_000, 7_250, 9_499 })
        {
            Assert.Equal(source, edits.ToSourceMs(edits.ToResultMs(source)!.Value));
        }

        Assert.Equal(500, edits.ToSourceMs(-100));
        Assert.Equal(9_500, edits.ToSourceMs(edits.ResultDurationMs + 1_000));
    }

    [Fact]
    public void NextKeptMs_InCut_JumpsToNextRange()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(2_000, 5_000).Trim(0, 8_000);

        Assert.Equal(1_000, edits.NextKeptMs(1_000));
        Assert.Equal(5_000, edits.NextKeptMs(2_000));
        Assert.Equal(5_000, edits.NextKeptMs(4_999));
        Assert.Null(edits.NextKeptMs(8_000));
    }

    [Fact]
    public void Validate_TooShort_ReturnsReason()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Trim(1_000, 1_100);

        Assert.Equal(EditDecisionList.TOO_SHORT_MESSAGE, edits.WhyNotSavable);
        Assert.Null(EditDecisionList.Whole(DURATION_MS).WhyNotSavable);
    }

    [Fact]
    public void Split_DividesTheKeptPartIntoSegmentsWithoutChangingWhatIsKept()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(3_000).Split(7_000);

        Assert.Equal([new TimeRange(0, DURATION_MS)], edits.Kept);
        Assert.Equal([new TimeRange(0, 3_000), new TimeRange(3_000, 7_000), new TimeRange(7_000, DURATION_MS)], edits.Segments);
        Assert.True(edits.IsUnchanged);
        Assert.False(edits.IsSameEdit(EditDecisionList.Whole(DURATION_MS)));
    }

    [Fact]
    public void Split_OnAnEdgeOrAnExistingPoint_ChangesNothing()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(4_000, 6_000).Split(2_000);

        Assert.Same(edits, edits.Split(0));
        Assert.Same(edits, edits.Split(6_000));
        Assert.Same(edits, edits.Split(2_000));
        Assert.Same(edits, edits.Split(DURATION_MS));
    }

    [Fact]
    public void Split_InACut_SaysWhy()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(4_000, 6_000);

        var refused = Assert.Throws<RecordingEditException>(() => edits.Split(5_000));
        Assert.Equal(EditDecisionList.SPLIT_IN_CUT_MESSAGE, refused.Message);
    }

    [Fact]
    public void CutOfASegment_DropsTheSplitPointsAtItsEdges()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(3_000).Split(7_000).Cut(3_000, 7_000);

        Assert.Equal([new TimeRange(0, 3_000), new TimeRange(7_000, DURATION_MS)], edits.Kept);
        Assert.Empty(edits.SplitPoints);
        Assert.Equal(edits.Kept, edits.Segments);
    }

    [Fact]
    public void Trim_KeepsTheSplitPointsStillInside()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(2_000).Split(5_000).Trim(3_000, 8_000);

        Assert.Equal([5_000L], edits.SplitPoints);
        Assert.Equal([new TimeRange(3_000, 5_000), new TimeRange(5_000, 8_000)], edits.Segments);
    }

    [Fact]
    public void Removed_IsEveryGapIncludingTheTrimmedEnds()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Trim(1_000, 9_000).Cut(4_000, 5_000);

        Assert.Equal([new TimeRange(0, 1_000), new TimeRange(4_000, 5_000), new TimeRange(9_000, DURATION_MS)], edits.Removed);
        Assert.Empty(EditDecisionList.Whole(DURATION_MS).Removed);
    }

    [Fact]
    public void Restore_BringsBackOneCutAndLeavesTheOthers()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(1_000, 2_000).Cut(6_000, 7_000).Restore(1_000, 2_000);

        Assert.Equal([new TimeRange(0, 6_000), new TimeRange(7_000, DURATION_MS)], edits.Kept);
    }

    [Fact]
    public void Join_RemovesOneSplitPoint_AndAnythingElseChangesNothing()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(4_000, 5_000).Split(2_000).Split(7_000);

        var joined = edits.Join(2_000);

        Assert.Equal([7_000L], joined.SplitPoints);
        Assert.Equal(edits.Kept, joined.Kept);
        Assert.Same(edits, edits.Join(3_000));
        Assert.Same(edits, edits.Join(4_000));
    }

    [Fact]
    public void SplitPointNear_FindsTheNearestWithinReachOnly()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(2_000).Split(2_300);

        Assert.Equal(2_300, edits.SplitPointNear(2_200, 150));
        Assert.Equal(2_000, edits.SplitPointNear(1_950, 100));
        Assert.Null(edits.SplitPointNear(5_000, 100));
    }

    [Fact]
    public void Mute_KeepsThePicture_MergesTouchingStretches_AndCountsAsAChange()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Mute(2_000, 3_000).Mute(2_500, 4_000).Mute(6_000, 7_000);

        Assert.Equal([new TimeRange(2_000, 4_000), new TimeRange(6_000, 7_000)], edits.Muted);
        Assert.Equal([new TimeRange(0, DURATION_MS)], edits.Kept);
        Assert.True(edits.IsUnchanged);
        Assert.True(edits.HasChanges);
        Assert.True(edits.IsSavable);
        Assert.False(edits.IsSameEdit(EditDecisionList.Whole(DURATION_MS)));
        Assert.True(edits.IsSameEdit(EditDecisionList.Whole(DURATION_MS).Mute(6_000, 7_000).Mute(2_000, 4_000)));
    }

    [Fact]
    public void Unmute_TakesOnlyThatSpanOut_LeavingTheRestMuted()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Mute(2_000, 6_000).Unmute(3_000, 4_000);

        Assert.Equal([new TimeRange(2_000, 3_000), new TimeRange(4_000, 6_000)], edits.Muted);
        Assert.Empty(edits.Unmute(0, DURATION_MS).Muted);
        Assert.False(edits.Unmute(0, DURATION_MS).HasChanges);
    }

    [Fact]
    public void MutedRangeAt_AndIsMuted_AnswerForTheWholeSpanOnly()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Mute(2_000, 4_000);

        Assert.Equal(new TimeRange(2_000, 4_000), edits.MutedRangeAt(3_000));
        Assert.Null(edits.MutedRangeAt(4_000));
        Assert.True(edits.IsMuted(2_500, 3_500));
        Assert.False(edits.IsMuted(1_500, 3_500));
    }

    [Fact]
    public void Mute_SurvivesSplitJoinCutAndRestore()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Mute(2_000, 4_000).Split(5_000).Cut(6_000, 7_000);

        Assert.Equal([new TimeRange(2_000, 4_000)], edits.Muted);
        Assert.Equal([new TimeRange(2_000, 4_000)], edits.Join(5_000).Restore(6_000, 7_000).Muted);
    }

    [Fact]
    public void MutedInResult_MapsToResultTime_AndDropsWhatIsCut()
    {
        // Cut [1000, 2000) and mute [1500, 3000) and [8000, 9000): in the result, [1000, 2000) and [7000, 8000).
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(1_000, 2_000).Mute(1_500, 3_000).Mute(8_000, 9_000);

        Assert.Equal([new TimeRange(1_000, 2_000), new TimeRange(7_000, 8_000)], edits.MutedInResult());
        Assert.Empty(EditDecisionList.Whole(DURATION_MS).Cut(1_000, 2_000).Mute(1_200, 1_800).MutedInResult());
    }

    [Fact]
    public void Split_IsAJoin_ThatChangesNothingPlayedUntilItHasATransition()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(4_000);

        // Offered as a join, but the result is still one run, as long as before.
        Assert.Equal([4_000L], edits.JoinPoints);
        Assert.Equal([new TimeRange(0, DURATION_MS)], edits.Runs);
        Assert.Equal(DURATION_MS, edits.ResultDurationMs);

        // A crossfade there breaks the run in two and overlaps the sides by its length.
        var faded = edits.WithTransition(4_000, TransitionKind.Crossfade, 500);
        var transition = Assert.Single(faded.Transitions);
        Assert.Equal((4_000L, TransitionKind.Crossfade, 500L), (transition.AtMs, transition.Kind, transition.LengthMs));
        Assert.Equal([new TimeRange(0, 4_000), new TimeRange(4_000, DURATION_MS)], faded.Runs);
        Assert.Equal(DURATION_MS - 500, faded.ResultDurationMs);

        // A plain cut again is one run again.
        var plain = faded.WithTransition(4_000, TransitionKind.None, 0);
        Assert.Empty(plain.Transitions);
        Assert.Equal([new TimeRange(0, DURATION_MS)], plain.Runs);
        Assert.Equal(DURATION_MS, plain.ResultDurationMs);
    }

    [Fact]
    public void JoiningASplit_TakesItsTransitionAway()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Split(4_000).WithTransition(4_000, TransitionKind.DipToBlack, 400).Join(4_000);

        Assert.Empty(edits.JoinPoints);
        Assert.Empty(edits.Transitions);
        Assert.Equal(DURATION_MS, edits.ResultDurationMs);
    }

    [Fact]
    public void JoinPoints_ListCutsAndSplits_InTheOrderTheyPlay()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(2_000, 3_000).Split(6_000).Split(1_000);

        Assert.Equal([1_000L, 3_000L, 6_000L], edits.JoinPoints);

        // Every join, splits included, takes a transition at once.
        var all = edits.WithTransitionEverywhere(TransitionKind.Crossfade, 300);
        Assert.Equal([1_000L, 3_000L, 6_000L], all.Transitions.Select(transition => transition.AtMs));
        Assert.Equal(DURATION_MS - 1_000 - (3 * 300), all.ResultDurationMs);
    }
}