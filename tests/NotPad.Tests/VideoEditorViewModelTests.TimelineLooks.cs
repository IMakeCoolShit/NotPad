using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels;
using NotPad.ViewModels.Timeline;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Text and effects are timeline items, as in CapCut: dropped at the playhead they last their full few seconds over
/// moved parts, and no trim, split, ripple delete, reorder or speed change on V1 moves or stretches them. Undo and redo
/// bring back every step, and Changes keeps telling where they are on the timeline.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task TimelineLooks_TextDroppedNextToAMovedPart_LastsItsFullLength_OverThePartsAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            editor.MovePartBefore(new TimeRange(2_000, 3_000), new TimeRange(0, 1_000));
            var timeline = editor.Timeline;
            var style = editor.Media.TextStyles.First(asset => asset.Payload is CaptionCard.None);

            Assert.True(await timeline.DropAsync(timeline.PreviewDrop(style, 0, SNAPPING_PIXELS_PER_MS)));

            // Over the moved part and on over the two after it: the whole video, one clip, not just the moved part.
            var caption = Assert.Single(editor.Edits!.Looks.Captions);
            Assert.Equal(new TimeRange(0, DURATION_MS), caption.Shown);
            Assert.Equal(new TimeRange(0, DURATION_MS), Assert.Single(timeline.TrackOf(SequenceTrackKind.Text).Clips).Item.Result);
        });

    [Fact]
    public Task TimelineLooks_StayPut_ThroughSpeedSplitRippleDeleteReorderAndTrim_AndUndoRedoBringBackEveryStepAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            TimeRange shown = new(500, 1_500);
            Assert.True(editor.AddCaptionAt(CaptionCard.None, shown));
            editor.SelectedLookId = null;
            Assert.True(editor.StartDrawingOver(shown, PictureEditMode.Hide));
            editor.AddHiddenArea(new PictureRect(0.1, 0.1, 0.2, 0.2));
            Assert.Equal(shown, Assert.Single(editor.Edits!.Looks.Hidden).Shown);
            var timeline = editor.Timeline;
            List<EditDecisionList> steps = [editor.Edits!];

            void AssertInPlace(string step)
            {
                var edits = editor.Edits!;
                Assert.True(edits.Looks.Captions.Single().Shown == shown, step);
                Assert.True(edits.Looks.Hidden.Single().Shown == shown, step);
                Assert.Equal(shown, edits.LookInResult(shown));
                Assert.Equal(shown, timeline.TrackOf(SequenceTrackKind.Text).Clips.Single().Item.Result);
                Assert.Equal(shown, timeline.TrackOf(SequenceTrackKind.Effects).Clips.Single().Item.Result);
                var text = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Text);
                Assert.Contains("0:00.5 – 0:01.5", text.Detail, StringComparison.Ordinal);
                steps.Add(edits);
            }

            // The first part at 2x: the parts after it move up under the caption, which stays.
            editor.SelectPart(new TimeRange(0, 1_000));
            editor.SpeedUpSelectionCommand.Execute(2d);
            Assert.Equal(DURATION_MS - 500, editor.Edits!.ResultDurationMs);
            AssertInPlace("speed");

            editor.SeekTo(1_500);
            editor.SplitAtPlayheadCommand.Execute(null);
            AssertInPlace("split");

            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Find(SequenceLayout.PartId(new TimeRange(1_000, 1_500))));
            timeline.RippleDeleteCommand.Execute(null);
            Assert.Equal(DURATION_MS - 1_000, editor.Edits!.ResultDurationMs);
            AssertInPlace("ripple delete");

            editor.MovePartBefore(new TimeRange(2_000, 3_000), new TimeRange(0, 1_000));
            Assert.True(editor.Edits!.IsReordered);
            AssertInPlace("reorder");

            var last = timeline.TrackOf(SequenceTrackKind.Video).Clips[^1];
            Assert.True(timeline.TrimClip(last, ClipEdge.End, last.Item.Result.EndMs - 200));
            AssertInPlace("trim");

            for (var index = steps.Count - 2; index >= 0; index--)
            {
                editor.UndoCommand.Execute(null);
                Assert.True(editor.Edits!.IsSameEdit(steps[index]), $"undo to step {index}");
            }

            for (var index = 1; index < steps.Count; index++)
            {
                editor.RedoCommand.Execute(null);
                Assert.True(editor.Edits!.IsSameEdit(steps[index]), $"redo to step {index}");
            }
        });

    [Fact]
    public Task TimelineLooks_SplitAtThePlayhead_SplitsOnTheTimeline_OverAMovedPartAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            editor.MovePartBefore(new TimeRange(2_000, 3_000), new TimeRange(0, 1_000));
            Assert.True(editor.AddCaptionAt(CaptionCard.None, new TimeRange(500, 2_500)));
            var timeline = editor.Timeline;

            // The playhead at 1.2 s of the timeline: 0.2 s into the first recorded part, which now plays second.
            editor.SeekToResult(1_200);
            Assert.Equal(200, editor.PositionMs);
            timeline.SplitCommand.Execute(null);

            Assert.Equal(
                [new TimeRange(500, 1_200), new TimeRange(1_200, 2_500)],
                editor.Edits!.Looks.Captions.Select(caption => caption.Shown).OrderBy(range => range.StartMs));
            Assert.Equal(VideoEditorViewModel.SPLIT_LOOK_TITLE, editor.ToastText);
        });
}
