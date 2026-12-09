using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels;
using NotPad.ViewModels.Media;
using NotPad.ViewModels.Timeline;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Dragging from the media panel onto the timeline: the ghost shows where each kind of tile lands (on its own track,
/// snapped, a clip in between V1's clips), says why where it can't go, and letting go adds it there as one undo step.
/// Music on A2 moves and trims like any clip.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    /// <summary>Wide enough that 80 ms either side of a cut or the playhead snaps to it.</summary>
    private const double SNAPPING_PIXELS_PER_MS = 0.1;

    [Fact]
    public Task Drop_TheGhostShowsWhereEachTileLands_OnItsOwnTrack_SnappedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.SeekTo(2_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.SeekTo(2_500);
            var timeline = editor.Timeline;
            var media = editor.Media;

            // Text over V1 still lands on V3, pulled onto the cut it was dropped near.
            var lowerThird = media.TextStyles.First(asset => asset.Payload is CaptionCard.LowerThird);
            var text = timeline.PreviewDrop(lowerThird, 1_040, SNAPPING_PIXELS_PER_MS);
            Assert.Equal((SequenceTrackKind.Text, 1_000d, 3_000d, true), (text.Track, text.StartMs, text.EndMs, text.IsAccepted));
            Assert.Same(text, timeline.DropPreview);
            Assert.Contains(lowerThird.Name, text.Text, StringComparison.Ordinal);

            var blur = timeline.PreviewDrop(media.Effects[0], 2_470, SNAPPING_PIXELS_PER_MS);
            Assert.Equal((SequenceTrackKind.Effects, 2_500d, true), (blur.Track, blur.StartMs, blur.IsAccepted));

            // A clip goes in between the V1 clips the pointer is between: the caret is at the next clip's start.
            var import = media.Clips[0];
            var clip = timeline.PreviewDrop(import, 1_600, SNAPPING_PIXELS_PER_MS);
            Assert.Equal((SequenceTrackKind.Video, 2_000d, true, true), (clip.Track, clip.StartMs, clip.IsInsert, clip.IsAccepted));
            Assert.Equal(DURATION_MS, timeline.PreviewDrop(import, DURATION_MS - 10, SNAPPING_PIXELS_PER_MS).StartMs);

            // Where it can't go the ghost says why: no music or transitions on a screen recording, nothing on a locked track.
            var music = media.AudioAssets.First(asset => asset.Kind == MediaAssetKind.MusicFile);
            var refused = timeline.PreviewDrop(music, 500, SNAPPING_PIXELS_PER_MS);
            Assert.Equal((SequenceTrackKind.Music, false, editor.AddMusicToolTip), (refused.Track, refused.IsAccepted, refused.Text));
            Assert.False(timeline.PreviewDrop(media.Transitions[0], 1_000, SNAPPING_PIXELS_PER_MS).IsAccepted);
            timeline.TrackOf(SequenceTrackKind.Text).IsLocked = true;
            var locked = timeline.PreviewDrop(lowerThird, 500, SNAPPING_PIXELS_PER_MS);
            Assert.False(locked.IsAccepted);
            Assert.Contains("locked", locked.Text, StringComparison.Ordinal);

            timeline.ClearDropPreview();
            Assert.Null(timeline.DropPreview);
        });

    [Fact]
    public Task Drop_LettingGo_AddsItWhereTheGhostWas_AsOneUndoStep_AndARefusedDropChangesNothingAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            var timeline = editor.Timeline;
            var lowerThird = editor.Media.TextStyles.First(asset => asset.Payload is CaptionCard.LowerThird);
            Assert.True(await timeline.DropAsync(timeline.PreviewDrop(lowerThird, 960, SNAPPING_PIXELS_PER_MS)));

            var caption = Assert.Single(editor.Edits!.Looks.Captions);
            Assert.Equal((CaptionCard.LowerThird, new TimeRange(1_000, DURATION_MS)), (caption.Card, caption.Shown));
            Assert.Null(timeline.DropPreview);
            editor.UndoCommand.Execute(null);
            Assert.Empty(editor.Edits!.Looks.Captions);
            var before = editor.Edits;

            var music = editor.Media.AudioAssets.First(asset => asset.Kind == MediaAssetKind.MusicFile);
            Assert.False(await timeline.DropAsync(timeline.PreviewDrop(music, 500, SNAPPING_PIXELS_PER_MS)));
            Assert.Same(before, editor.Edits);
        });

    [Fact]
    public Task Drop_AClip_GoesBeforeThePartItWasDroppedInFrontOf_EvenIfTheTimelineChangedWhileItWasMadeAsync() => RunAsync(
        async (editor, service) =>
        {
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS);
            service.HoldClip = new TaskCompletionSource();
            await LoadAsync(editor);
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.SeekTo(2_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.ClipChoices.Add(new ClipChoiceItem(new ClipChoice("one", "one.mp4", ClipKind.Video, 500), "one", string.Empty));
            var tile = editor.Media.Clips.First(asset => asset.Kind == MediaAssetKind.Clip);

            // Dropped between the second and third parts: in front of 2-3 s.
            var drop = editor.Timeline.DropAssetAsync(tile, SequenceTrackKind.Video, 1_600);

            // While it is made, the first part is cut away: its old place (third) would now be last.
            Assert.True(editor.ApplyEdit("Cut", edits => edits.Cut(0, 1_000)));
            service.HoldClip.SetResult();
            Assert.True(await drop);

            var clip = Assert.Single(editor.Edits!.Clips);
            Assert.Equal([new TimeRange(1_000, 2_000), clip.Range, new TimeRange(2_000, DURATION_MS)], editor.Edits.PartOrder);
        });

    [Fact]
    public Task CtrlD_OnAVideoClip_PlaysACopyRightAfterIt_AsOneUndoStepAsync() => RunAsync(
        async (editor, service) =>
        {
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS);
            service.HoldClip = new TaskCompletionSource();
            service.HoldClip.SetResult();
            await LoadAsync(editor);
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            var timeline = editor.Timeline;
            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Clips[0]);
            Assert.True(timeline.DuplicateCommand.CanExecute(null));

            await ((CommunityToolkit.Mvvm.Input.IAsyncRelayCommand)timeline.DuplicateCommand).ExecuteAsync(null);

            Assert.Equal([new TimeRange(0, 1_000)], service.Excerpts);
            var copy = Assert.Single(editor.Edits!.Clips);
            Assert.Equal([new TimeRange(0, 1_000), copy.Range, new TimeRange(1_000, DURATION_MS)], editor.Edits.PartOrder);
            Assert.Equal(DURATION_MS + 1_000, editor.Edits.ResultDurationMs);
            Assert.Equal(VideoEditorViewModel.DUPLICATE_TITLE, editor.ToastText);

            editor.UndoCommand.Execute(null);
            Assert.Empty(editor.Edits!.Clips);
            Assert.Equal(DURATION_MS, editor.Edits.ResultDurationMs);
        });

    [Fact]
    public Task Drop_ATransition_ShowsOnTheNearestCut_AndGoesThereAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(2_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            var crossfade = editor.Media.Transitions.First(asset => asset.Payload is TransitionKind.Crossfade);

            var ghost = editor.Timeline.PreviewDrop(crossfade, 1_700, SNAPPING_PIXELS_PER_MS);

            Assert.True(ghost.IsAccepted);
            Assert.Equal(2_000, (ghost.StartMs + ghost.EndMs) / 2, 3);
            Assert.True(await editor.Timeline.DropAsync(ghost));
            Assert.Equal((2_000L, TransitionKind.Crossfade), (editor.Edits!.Transitions.Single().AtMs, editor.Edits.Transitions.Single().Kind));
        },
        mp4: true);

    [Fact]
    public Task Razor_OnATransition_SplitsNothing_ButStillSplitsOutsideItAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(2_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            var timeline = editor.Timeline;
            var crossfade = editor.Media.Transitions.First(asset => asset.Payload is TransitionKind.Crossfade);
            Assert.True(await timeline.DropAssetAsync(crossfade, SequenceTrackKind.Video, 2_000));
            var cut = Assert.Single(timeline.Layout.Cuts);
            var half = cut.Transition!.Value.LengthMs / 2.0;
            var before = editor.Edits;

            Assert.False(timeline.SplitAt(cut.AtResultMs + (half / 2)));
            Assert.False(timeline.SplitAt(cut.AtResultMs - (half / 2)));
            Assert.Same(before, editor.Edits);

            Assert.True(timeline.SplitAt(500));
            Assert.Equal(2, editor.Edits!.SplitPoints.Count);
        },
        mp4: true);

    [Fact]
    public Task Timeline_Music_MovesAndTrimsLikeAnyClip_EachOneUndoStepAsync() => RunAsync(
        async (editor, service) =>
        {
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS).WithMusic(new BackgroundMusic("song.mp3", "Song", 1_000));
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            TimelineClipViewModel Music() => Assert.Single(timeline.TrackOf(SequenceTrackKind.Music).Clips);
            Assert.True(Music().CanMove && Music().CanTrim);
            Assert.Contains("Drag it to move it", Music().ToolTip, StringComparison.Ordinal);
            Assert.False(editor.IsMusicPlaced);

            Assert.True(timeline.MoveClip(Music(), 1_000));
            Assert.Equal(new TimeRange(1_000, DURATION_MS), Music().Item.Result);
            Assert.True(editor.IsMusicPlaced);

            Assert.True(timeline.TrimClip(Music(), ClipEdge.End, 2_500));
            Assert.Equal((1_000L, 0L, 1_500L), (editor.Edits!.Music!.AtResultMs, editor.Edits.Music.FromMs, editor.Edits.Music.PlayMs));

            // The start trimmed in plays from further into the song; it can't be dragged out past the song's own start.
            Assert.True(timeline.TrimClip(Music(), ClipEdge.Start, 1_400));
            Assert.Equal((1_400L, 400L, 1_100L), (editor.Edits!.Music!.AtResultMs, editor.Edits.Music.FromMs, editor.Edits.Music.PlayMs));
            Assert.True(timeline.TrimClip(Music(), ClipEdge.Start, 200));
            Assert.Equal(1_000, editor.Edits!.Music!.AtResultMs);
            Assert.StartsWith("Plays from", editor.MusicSummaryText, StringComparison.Ordinal);

            editor.UndoCommand.Execute(null);
            Assert.Equal(1_400, editor.Edits!.Music!.AtResultMs);

            editor.PlayMusicUnderWholeVideoCommand.Execute(null);
            Assert.False(editor.IsMusicPlaced);
            Assert.Equal(new TimeRange(0, DURATION_MS), Music().Item.Result);

            timeline.TrackOf(SequenceTrackKind.Music).IsLocked = true;
            Assert.False(timeline.MoveClip(Music(), 500));
        });
}
