using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Timeline;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// What the independent review of the timeline found: a trim let go where the edge is drawn changes nothing next to a
/// transition; one piece of a caption over a cut trims or moves the whole caption, not just itself; separate drags are
/// separate undo steps; a locked V1 refuses a split and a cut of the marks; and the ruler's end on a reordered edit is the
/// end.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task Gauntlet_TrimLetGoAtTheDrawnEdge_NextToATransition_ChangesNothingAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_500);
            editor.SplitAtPlayheadCommand.Execute(null);
            var timeline = editor.Timeline;
            Assert.True(timeline.SetTransitionAt(Assert.Single(timeline.Layout.Cuts), TransitionKind.Crossfade));
            var before = editor.Edits!.Kept;

            var video = timeline.TrackOf(SequenceTrackKind.Video).Clips;
            Assert.False(timeline.TrimClip(video[0], ClipEdge.End, video[0].EndMs));
            Assert.False(timeline.TrimClip(video[0], ClipEdge.End, video[0].EndMs + 100));
            Assert.False(timeline.TrimClip(video[1], ClipEdge.Start, video[1].StartMs));
            Assert.False(timeline.TrimClip(video[1], ClipEdge.Start, video[1].StartMs - 100));
            Assert.Equal(before, editor.Edits!.Kept);
        },
        mp4: true);

    [Fact]
    public Task Gauntlet_OnePieceOfACaptionOverACut_TrimsAndMovesTheWholeCaptionAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Assert.True(editor.AddCaptionAt(CaptionCard.None, new TimeRange(500, 2_500)));
            var timeline = editor.Timeline;
            var id = timeline.SelectedClip!.Id;
            Mark(editor, 1_000, 1_500);
            editor.CutSelectionCommand.Execute(null);
            List<TimelineClipViewModel> Pieces() => [.. timeline.TrackOf(SequenceTrackKind.Text).Clips.Where(clip => clip.Id == id).OrderBy(clip => clip.StartMs)];
            TimeRange Shown() => editor.Edits!.Looks.Captions.Single().Shown;
            Assert.Equal(2, Pieces().Count);

            // The first piece's end is the cut: dragged past it, the caption keeps its second piece.
            Assert.False(timeline.TrimClip(Pieces()[0], ClipEdge.End, 1_200));
            Assert.Equal(new TimeRange(500, 2_500), Shown());

            // The last piece's end is the caption's end.
            Assert.True(timeline.TrimClip(Pieces()[1], ClipEdge.End, 1_800));
            Assert.Equal(new TimeRange(500, 2_300), Shown());

            // Moving the first piece moves the whole caption, as long as it was.
            Assert.True(timeline.MoveClip(Pieces()[0], 600));
            Assert.Equal(new TimeRange(600, 2_400), Shown());
        });

    [Fact]
    public Task Gauntlet_VolumeOnTwoClips_AndATransitionsLength_AreSeparateUndoStepsAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_500);
            editor.SplitAtPlayheadCommand.Execute(null);
            var timeline = editor.Timeline;
            var sound = timeline.TrackOf(SequenceTrackKind.RecordingSound);

            Assert.True(timeline.SetClipVolume(sound.Clips[0], 0.5));
            Assert.True(timeline.SetClipVolume(sound.Clips[1], 1.5));
            editor.UndoCommand.Execute(null);
            Assert.Equal(0.5, editor.Edits!.VolumeAt(500), 3);
            Assert.Equal(1, editor.Edits!.VolumeAt(2_000), 3);

            Assert.True(timeline.SetTransitionAt(Assert.Single(timeline.Layout.Cuts), TransitionKind.Crossfade));
            Assert.True(timeline.SetTransitionLength(timeline.SelectedCut!, 600));
            editor.UndoCommand.Execute(null);
            Assert.Equal(JoinTransition.DEFAULT_MS, editor.Edits!.TransitionAt(1_500)?.LengthMs);
        },
        mp4: true);

    [Fact]
    public Task Gauntlet_ALockedV1_RefusesTheSplitKey_AndDeletingTheMarkedStretchAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            timeline.TrackOf(SequenceTrackKind.Video).IsLocked = true;

            editor.SeekTo(1_500);
            timeline.SplitCommand.Execute(null);
            Assert.Empty(editor.Edits!.SplitPoints);

            Mark(editor, 500, 1_000);
            Assert.False(timeline.DeleteCommand.CanExecute(null));
            Assert.Equal([new TimeRange(0, DURATION_MS)], editor.Edits!.Kept);
        });

    [Fact]
    public Task Gauntlet_TheRulersEnd_OnAReorderedEdit_PutsThePlayheadAtTheEndAsync() => RunAsync(
        async (editor, service) =>
        {
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS).Split(1_500).MovePart(new TimeRange(1_500, DURATION_MS), 0);
            await LoadAsync(editor);

            editor.SeekToResult(DURATION_MS);

            Assert.InRange(editor.PlayheadResultMs, DURATION_MS - 2, DURATION_MS);
        });
}
