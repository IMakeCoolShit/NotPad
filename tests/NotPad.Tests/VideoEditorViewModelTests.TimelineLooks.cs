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
                Assert.Equal(shown, edits.TextInResult(shown));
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

    [Fact]
    public Task TimelineLooks_PastTheVideosEnd_TheResultGoesOnBlack_ThePlayheadGoesThere_AndPlayingRunsToItsEndAsync() => RunAsync(
        async (editor, service) =>
        {
            await LoadAsync(editor);
            Assert.True(editor.AddCaptionAt(CaptionCard.None, new TimeRange(2_000, DURATION_MS)));
            Mark(editor, 0, 1_000);
            editor.CutSelectionCommand.Execute(null);

            // 2 s of video under a caption to 3 s: the result, its clock and the ruler all say 3 s.
            Assert.Equal((2_000L, DURATION_MS), (editor.Edits!.VideoDurationMs, editor.Edits!.ResultDurationMs));
            Assert.Equal(DURATION_MS, editor.Timeline.Layout.DurationMs);
            Assert.Equal(editor.ResultText, editor.DurationText);
            Assert.Equal("0:03.0", editor.ResultText);

            // The ruler past the video's end: the playhead goes there, black with the caption on it.
            editor.Timeline.SeekTo(2_500);
            Assert.True(editor.IsPastVideoEnd);
            Assert.Equal(2_500, editor.PlayheadResultMs);
            Assert.Equal(2_500, editor.LookPositionMs);
            Assert.Equal("0:02.5", editor.PositionText);
            await TestWait.UntilAsync(() => editor.Preview != null, "the picture past the video's end");

            // Playing from the video runs on through the black to the result's end, and stops there.
            editor.SeekTo(2_500);
            Assert.False(editor.IsPastVideoEnd);
            editor.TogglePlayCommand.Execute(null);
            for (var tick = 0; editor.IsPlaying && tick < 100; tick++)
            {
                var before = editor.PlayheadResultMs;
                service.Time.Advance(TimeSpan.FromMilliseconds(PLAY_STEP_MS));
                await TestWait.UntilAsync(() => editor.PlayheadResultMs != before || !editor.IsPlaying, "a playback tick");
            }

            Assert.False(editor.IsPlaying);
            Assert.True(editor.IsPastVideoEnd);
            Assert.Equal(DURATION_MS, editor.PlayheadResultMs);

            // Undone, the video is long enough again: no black, the playhead back on the video.
            editor.UndoCommand.Execute(null);
            Assert.Equal(DURATION_MS, editor.Edits!.ResultDurationMs);
            Assert.Equal(0, editor.Edits!.TailMs);
            Assert.False(editor.IsPastVideoEnd);
            editor.RedoCommand.Execute(null);
            editor.GoToEndCommand.Execute(null);
            Assert.True(editor.IsPastVideoEnd);
            Assert.Equal(DURATION_MS, editor.PlayheadResultMs);
        });
}
