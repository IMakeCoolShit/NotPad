using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The Edit page's order of the parts: Move earlier and later on the selected part, a drag from the timeline, each one
/// undo step, listed in Changes as "Moved part" whose × puts just that part back, and playback in the new order.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task Arrange_MoveLater_PlaysTheSelectedPartLater_IsListed_AndItsXPutsItBackAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Assert.False(editor.CanArrangeParts);
            Assert.StartsWith("Split the recording", editor.ArrangeTargetText, StringComparison.Ordinal);
            SplitIntoThree(editor);
            Assert.True(editor.CanArrangeParts);

            Mark(editor, 0, 1_000);
            Assert.Equal("The part 0:00.0 – 0:01.0 plays 1st of 3.", editor.ArrangeTargetText);
            Assert.False(editor.MovePartEarlierCommand.CanExecute(null));
            editor.MovePartLaterCommand.Execute(null);
            editor.MovePartLaterCommand.Execute(null);

            Assert.Equal([new TimeRange(1_000, 2_000), new TimeRange(2_000, 3_000), new TimeRange(0, 1_000)], editor.PartOrder);
            Assert.Equal("The part 0:02.0 – 0:03.0 plays 3rd of 3.", editor.ArrangeTargetText);
            Assert.False(editor.MovePartLaterCommand.CanExecute(null));
            Assert.True(editor.IsReordered);
            var change = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.MovedPart);
            Assert.Equal(("Moved part", "0:02.0 – 0:03.0 to the end"), (change.Title, change.Detail));

            editor.UndoCommand.Execute(null);
            Assert.Equal(1, editor.Edits!.PlaceOf(new TimeRange(0, 1_000)));
            editor.RedoCommand.Execute(null);

            editor.RemoveChangeCommand.Execute(change);
            Assert.False(editor.IsReordered);
            Assert.DoesNotContain(editor.Changes, change => change.Kind == EditorChangeKind.MovedPart);
        });

    [Fact]
    public Task Arrange_DragFromTheTimeline_MovesThePartBeforeAnother_AndRecordedOrderPutsAllBackAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);

            editor.MovePartBefore(new TimeRange(2_000, 3_000), new TimeRange(0, 1_000));

            Assert.Equal(new TimeRange(2_000, 3_000), editor.PartOrder[0]);
            var change = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.MovedPart);
            Assert.Equal("0:00.0 – 0:01.0 to the start", change.Detail);
            Assert.Equal("Undo “Move part 0:02.0 – 0:03.0 to the start” (Ctrl+Z)", editor.UndoToolTip);

            editor.PlayInRecordedOrderCommand.Execute(null);
            Assert.False(editor.IsReordered);
            Assert.False(editor.PlayInRecordedOrderCommand.CanExecute(null));
        });

    [Fact]
    public Task Arrange_WithNothingSelected_MovesThePartUnderThePlayhead_AndPlaybackFollowsTheOrderAsync() => RunAsync(
        async (editor, service) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            editor.ClearMarksCommand.Execute(null);
            editor.SeekTo(2_500);

            editor.MovePartEarlierCommand.Execute(null);
            editor.MovePartEarlierCommand.Execute(null);
            Assert.Equal(new TimeRange(2_000, 3_000), editor.PartOrder[0]);

            // From the start of the result: the moved part, then on to the first part, ending at the end of the second.
            editor.SeekTo(2_000);
            await PlayToTheEndAsync(editor, service);
            Assert.InRange(editor.PositionMs, 1_900, 2_000);
        });

    [Fact]
    public Task Transport_HomeEndAndFrameSteps_FollowTheTimeline_NotTheRecordingAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);

            // Both ends trimmed: Home is the first kept frame and End the last, neither on a moment cut away.
            editor.TrimEnds(500, 2_500);
            editor.GoToStartCommand.Execute(null);
            Assert.Equal((500, false), (editor.PositionMs, editor.IsInCut));
            editor.GoToEndCommand.Execute(null);
            Assert.Equal((2_499, false), (editor.PositionMs, editor.IsInCut));
            Assert.Equal(("0:01.9", "0:02.4 in recording"), (editor.PositionText, editor.RecordingPositionText));

            // The second half moved to the front: Home and End are the ends of what plays first and last.
            editor.SeekTo(1_500);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.MovePartBefore(new TimeRange(1_500, 2_500), new TimeRange(500, 1_500));
            editor.GoToStartCommand.Execute(null);
            Assert.Equal(1_500, editor.PositionMs);
            editor.GoToEndCommand.Execute(null);
            Assert.Equal(1_499, editor.PositionMs);

            // A frame on from the end of the part played first is the start of the one played next.
            editor.SeekTo(2_400);
            editor.StepForwardCommand.Execute(null);
            Assert.Equal(500, editor.PositionMs);
            editor.StepBackCommand.Execute(null);
            Assert.Equal(2_400, editor.PositionMs);
            Assert.False(editor.IsInCut);
        });

    [Fact]
    public Task Toasts_QuoteTheTimelinesTimes_SoSplitAtMatchesTheRulerAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.TrimEnds(500, DURATION_MS);

            editor.SeekToResult(1_000);
            editor.Timeline.SplitCommand.Execute(null);
            Assert.Equal("Split at 0:01.0", editor.ToastText);
            Assert.Equal("Undo “Split at 0:01.0” (Ctrl+Z)", editor.UndoToolTip);
            Assert.Equal(("0:01.0", "0:02.5"), (editor.PositionText, editor.DurationText));
        });

    private static void SplitIntoThree(VideoEditorViewModel editor)
    {
        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        editor.SeekTo(2_000);
        editor.SplitAtPlayheadCommand.Execute(null);
    }
}
