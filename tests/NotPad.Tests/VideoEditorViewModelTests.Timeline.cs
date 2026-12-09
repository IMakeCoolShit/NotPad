using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels;
using NotPad.ViewModels.Timeline;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The timeline in result time: its tracks follow the edit, a click selects exactly a part (and marks nothing) or a look, voice or the music, and every gesture (trim, move, razor, transition, fade, volume, delete) is one undo
/// step through the editor's own edits, with the voice-overs kept in step with the picture while Link is on.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task Timeline_FollowsTheEdit_AndKeepsTheClipsAnEditLeftAloneAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            var video = timeline.TrackOf(SequenceTrackKind.Video);
            Assert.Equal(new TimeRange(0, DURATION_MS), Assert.Single(video.Clips).Item.Result);
            Assert.Equal(6, timeline.Tracks.Count);
            Assert.Equal("V3", timeline.Tracks[0].ShortName);

            SplitIntoThree(editor);
            var first = video.Clips[0];
            Assert.Equal(3, video.Clips.Count);

            Mark(editor, 2_200, 2_400);
            editor.CutSelectionCommand.Execute(null);

            Assert.Same(first, video.Clips[0]);
            Assert.Equal(DURATION_MS - 200, timeline.Layout.DurationMs);
            Assert.Equal(DURATION_MS - 200, timeline.Viewport.DurationMs);
        });

    [Fact]
    public Task Timeline_ClickingAPart_SelectsExactlyItsSourceRange_EvenWhenMovedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            editor.MovePartBefore(new TimeRange(2_000, 3_000), new TimeRange(0, 1_000));
            var timeline = editor.Timeline;
            var clip = timeline.TrackOf(SequenceTrackKind.Video).Clips[0];

            timeline.Select(clip);

            Assert.Equal(new TimeRange(2_000, 3_000), editor.SelectedPart);
            Assert.Equal(new TimeRange(2_000, 3_000), editor.SelectionRange);
            Assert.Equal((null, null), (editor.InMs, editor.OutMs));
            Assert.True(clip.IsSelected);
            Assert.Same(clip, timeline.SelectedClip);

            var sound = timeline.TrackOf(SequenceTrackKind.RecordingSound).Clips[1];
            timeline.Select(sound);
            Assert.Equal(new TimeRange(0, 1_000), editor.SelectedPart);
            Assert.False(clip.IsSelected);
            Assert.Same(sound, timeline.SelectedClip);

            timeline.Select(null);
            Assert.Null(editor.SelectedPart);
            Assert.False(editor.HasSelection);
        });

    [Fact]
    public Task Timeline_MarksSetByHand_LetGoOfTheClip_AndLooksPickedElsewhereSelectTheirClipAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            var timeline = editor.Timeline;
            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Clips[1]);

            // Marking a start and end by hand: they are what the part commands act on now, not the clip.
            Mark(editor, 1_000, 1_500);
            Assert.Null(timeline.SelectedClip);
            Assert.Null(editor.SelectedPart);
            Assert.Equal(new TimeRange(1_000, 1_500), editor.SelectionRange);

            Assert.True(editor.AddCaptionAt(CaptionCard.None, new TimeRange(500, 1_500)));
            var caption = Assert.Single(timeline.TrackOf(SequenceTrackKind.Text).Clips);
            Assert.Same(caption, timeline.SelectedClip);
            Assert.Equal(VideoEditorViewModel.DEFAULT_CAPTION_TEXT, caption.Label);

            editor.SelectedLookId = null;
            Assert.Null(timeline.SelectedClip);
            editor.SelectedLookId = caption.Id;
            Assert.Same(caption, timeline.SelectedClip);
        });

    [Fact]
    public Task Timeline_TrimV1_InwardCuts_OutwardBringsBack_EachOneUndoStep_AndPartsStaySeparateAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            var timeline = editor.Timeline;
            var second = timeline.TrackOf(SequenceTrackKind.Video).Clips[1];

            Assert.True(timeline.TrimClip(second, ClipEdge.Start, 1_500));
            Assert.Equal([new TimeRange(0, 1_000), new TimeRange(1_500, DURATION_MS)], editor.Edits!.Kept);
            Assert.Equal(new TimeRange(1_500, DURATION_MS), timeline.SelectedClip?.Part?.Source);
            Assert.Equal(new TimeRange(1_500, DURATION_MS), editor.SelectedPart);

            second = timeline.TrackOf(SequenceTrackKind.Video).Clips[1];
            Assert.True(timeline.TrimClip(second, ClipEdge.Start, -5_000));
            Assert.Equal([new TimeRange(0, 1_000), new TimeRange(1_000, DURATION_MS)], editor.Edits!.Segments);
            Assert.Equal(2, timeline.TrackOf(SequenceTrackKind.Video).Clips.Count);

            editor.UndoCommand.Execute(null);
            Assert.Equal([new TimeRange(0, 1_000), new TimeRange(1_500, DURATION_MS)], editor.Edits!.Kept);

            var first = timeline.TrackOf(SequenceTrackKind.Video).Clips[0];
            Assert.False(timeline.TrimClip(first, ClipEdge.Start, -100));
            Assert.True(timeline.TrimClip(first, ClipEdge.End, 600));
            Assert.Equal([new TimeRange(0, 600), new TimeRange(1_500, DURATION_MS)], editor.Edits!.Kept);
        });

    [Fact]
    public Task Timeline_RippleDelete_WithLink_MovesTheVoicesAfterIt_WithoutLinkLeavesThemAsync() => RunAsync(
        async (editor, service) =>
        {
            var voice = new VoiceOver(Guid.NewGuid(), "voice.wav", "Voice", 300, 2_500);
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS).Split(1_000).Split(2_000).WithVoice(voice);
            await LoadAsync(editor);
            var timeline = editor.Timeline;

            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Clips[1]);
            timeline.RippleDeleteCommand.Execute(null);

            Assert.Equal(1_500, Assert.Single(editor.Edits!.Voices).AtResultMs);
            Assert.Null(timeline.SelectedClip);

            editor.UndoCommand.Execute(null);
            timeline.ToggleLinkCommand.Execute(null);
            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Clips[1]);
            timeline.DeleteCommand.Execute(null);
            Assert.Equal(2_500, Assert.Single(editor.Edits!.Voices).AtResultMs);
        });

    [Fact]
    public Task Timeline_MoveV1_PlaysThePartWhereItsMiddleLands_AsOneUndoStepAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            var timeline = editor.Timeline;
            var steps = editor.Changes.Count;

            Assert.True(timeline.MoveClip(timeline.TrackOf(SequenceTrackKind.Video).Clips[0], 2_000));

            Assert.Equal([new TimeRange(1_000, 2_000), new TimeRange(2_000, 3_000), new TimeRange(0, 1_000)], editor.PartOrder);
            Assert.Equal(new TimeRange(0, 1_000), timeline.SelectedClip?.Part?.Source);
            Assert.Equal(steps + 1, editor.Changes.Count);
            Assert.False(timeline.MoveClip(timeline.SelectedClip!, 2_000));

            Assert.True(timeline.MoveClip(timeline.SelectedClip!, 0, v1Place: 0));
            Assert.False(editor.IsReordered);
        });

    [Fact]
    public Task Timeline_Razor_SplitsWhereClicked_AndALockedTrackRefusesEverythingAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            timeline.RazorToolCommand.Execute(null);
            Assert.True(timeline.IsRazor);

            Assert.True(timeline.SplitAt(1_500));
            Assert.Contains(1_500L, editor.Edits!.SplitPoints);
            Assert.False(timeline.SplitAt(1_500));

            var video = timeline.TrackOf(SequenceTrackKind.Video);
            video.IsLocked = true;
            Assert.False(timeline.SplitAt(500));
            timeline.Select(video.Clips[0]);
            Assert.Null(timeline.SelectedClip);
            Assert.False(timeline.TrimClip(video.Clips[0], ClipEdge.End, 1_000));
            Assert.False(timeline.MoveClip(video.Clips[0], 2_000));
        });

    [Fact]
    public Task Timeline_TransitionOnAPlainSplit_IsTakenAndSelected_AndDeleteTakesItAwayAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_500);
            editor.SplitAtPlayheadCommand.Execute(null);
            var timeline = editor.Timeline;
            var cut = Assert.Single(timeline.Layout.Cuts);
            Assert.True(cut.IsSplitOnly);

            Assert.True(timeline.SetTransitionAt(cut, TransitionKind.Crossfade));

            Assert.Equal(TransitionKind.Crossfade, editor.Edits!.TransitionAt(1_500)?.Kind);
            Assert.Equal(TransitionKind.Crossfade, timeline.SelectedCut?.Transition?.Kind);
            Assert.Equal(1_500, editor.SelectedJoin?.AtMs);
            Assert.True(timeline.SetTransitionLength(timeline.SelectedCut!, 600));
            Assert.Equal(600, editor.Edits!.TransitionAt(1_500)?.LengthMs);

            timeline.DeleteCommand.Execute(null);
            Assert.Null(editor.Edits!.TransitionAt(1_500));
        },
        mp4: true);

    [Fact]
    public Task Timeline_Transition_OnAScreenRecording_IsRefusedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_500);
            editor.SplitAtPlayheadCommand.Execute(null);

            Assert.False(editor.Timeline.SetTransitionAt(editor.Timeline.Layout.Cuts[0], TransitionKind.Crossfade));
            Assert.Empty(editor.Edits!.Transitions);
        });

    [Fact]
    public Task Timeline_FadesAndVolume_OnTheirClips_AreOneStepEachAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            var timeline = editor.Timeline;
            var video = timeline.TrackOf(SequenceTrackKind.Video).Clips;

            Assert.False(timeline.SetFade(video[1], ClipEdge.Start, 500));
            Assert.True(timeline.SetFade(video[0], ClipEdge.Start, 800));
            Assert.True(editor.Edits!.Looks.FadeIn);
            Assert.Equal(800, editor.Edits!.Looks.FadeMs);
            Assert.True(timeline.SetFade(timeline.TrackOf(SequenceTrackKind.Video).Clips[2], ClipEdge.End, 800));
            Assert.True(editor.Edits!.Looks.FadeOut);

            var sound = timeline.TrackOf(SequenceTrackKind.RecordingSound).Clips[1];
            Assert.True(timeline.SetFade(sound, ClipEdge.Start, 300));
            Assert.Contains(editor.Edits!.PartFades, fade => fade.EdgeMs == 1_000 && fade.Edge == FadeEdge.In && fade.LengthMs == 300);

            Assert.True(timeline.SetClipVolume(timeline.TrackOf(SequenceTrackKind.RecordingSound).Clips[1], 0.5));
            Assert.Equal(0.5, editor.Edits!.VolumeAt(1_500), 3);
            Assert.Equal(1, editor.Edits!.VolumeAt(500), 3);
            Assert.False(timeline.SetClipVolume(timeline.TrackOf(SequenceTrackKind.RecordingSound).Clips[1], 0.5));
        });

    [Fact]
    public Task Timeline_Captions_TrimAndMoveFreelyOverCuts_WithinTheVideoAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Mark(editor, 1_500, 2_000);
            editor.CutSelectionCommand.Execute(null);
            Assert.True(editor.AddCaptionAt(CaptionCard.None, new TimeRange(500, 1_000)));
            var timeline = editor.Timeline;
            var id = timeline.SelectedClip!.Id;
            TimelineClipViewModel Clip() => timeline.TrackOf(SequenceTrackKind.Text).Find(id)!;

            // Over the cut, as any timeline item goes.
            Assert.True(timeline.TrimClip(timeline.SelectedClip!, ClipEdge.End, 2_400));
            Assert.Equal(new TimeRange(500, 2_400), editor.Edits!.Looks.Captions.Single().Shown);

            // Kept on the timeline, as long as it is: it stops at the video's end (2.5 s).
            Assert.True(timeline.MoveClip(Clip(), 1_200));
            Assert.Equal(new TimeRange(600, 2_500), editor.Edits!.Looks.Captions.Single().Shown);
            Assert.False(timeline.TrimClip(Clip(), ClipEdge.End, 3_000));

            Assert.True(timeline.TrimClip(Clip(), ClipEdge.Start, 0));
            Assert.Equal(new TimeRange(0, 2_500), editor.Edits!.Looks.Captions.Single().Shown);
            Assert.True(timeline.TrimClip(Clip(), ClipEdge.Start, 2_450));
            Assert.Equal(new TimeRange(2_400, 2_500), editor.Edits!.Looks.Captions.Single().Shown);
        });

    [Fact]
    public Task Timeline_DeleteAndDuplicate_ALook_AreOneStepEachAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Assert.True(editor.AddCaptionAt(CaptionCard.None, new TimeRange(0, 1_000)));
            var timeline = editor.Timeline;

            timeline.DuplicateCommand.Execute(null);
            Assert.Equal(2, editor.Edits!.Looks.Captions.Count);
            Assert.Equal(new TimeRange(1_000, 2_000), editor.Edits!.Looks.Captions.Single(caption => caption.Id == editor.SelectedLookId).Shown);

            timeline.DeleteCommand.Execute(null);
            Assert.Single(editor.Edits!.Looks.Captions);
            Assert.Null(timeline.SelectedClip);
            editor.UndoCommand.Execute(null);
            Assert.Equal(2, editor.Edits!.Looks.Captions.Count);
        });

    [Fact]
    public Task Timeline_VoicesAndMusic_SelectAsThemselves_AndChangeThroughTheirOwnEditsAsync() => RunAsync(
        async (editor, service) =>
        {
            var voice = new VoiceOver(Guid.NewGuid(), "voice.wav", "Voice", 500, 1_000);
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS).WithVoice(voice).WithMusic(new BackgroundMusic("song.mp3", "Song", 1_000));
            await LoadAsync(editor);
            var timeline = editor.Timeline;

            var music = Assert.Single(timeline.TrackOf(SequenceTrackKind.Music).Clips);
            Assert.True(music.CanMove && music.CanTrim);
            timeline.Select(music);
            Assert.True(editor.IsMusicSelected);
            Assert.True(timeline.SetClipVolume(music, 0.8));
            Assert.Equal(0.8, editor.Edits!.Music!.Volume, 3);
            Assert.True(timeline.SetFade(music, ClipEdge.End, 3_000));
            Assert.Equal(3_000, editor.Edits!.Music!.FadeOutMs);

            var spoken = timeline.TrackOf(SequenceTrackKind.Voice).Find(voice.Id)!;
            timeline.Select(spoken);
            Assert.Equal(voice.Id, editor.SelectedVoiceId);
            Assert.False(editor.IsMusicSelected);
            Assert.True(timeline.MoveClip(spoken, 2_000));
            Assert.Equal(2_000, editor.Edits!.Voices.Single().AtResultMs);
            Assert.Same(timeline.TrackOf(SequenceTrackKind.Voice).Find(voice.Id), timeline.SelectedClip);

            timeline.DeleteCommand.Execute(null);
            Assert.Empty(editor.Edits!.Voices);
            Assert.Null(editor.SelectedVoiceId);
            Assert.Null(timeline.SelectedClip);
        });

    [Fact]
    public Task Timeline_Snap_PullsToCutsAndThePlayhead_OnlyWhenOnAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.SeekTo(2_500);
            var timeline = editor.Timeline;

            Assert.Equal(1_000, timeline.Snap(1_050, 0.1));
            Assert.Equal(2_500, timeline.Snap(2_460, 0.1));
            Assert.Equal(1_200, timeline.Snap(1_200, 0.1));

            timeline.ToggleSnapCommand.Execute(null);
            Assert.Equal(1_050, timeline.Snap(1_050, 0.1));
        });

    [Fact]
    public Task Timeline_PlayheadInResultTime_AndSeekingThere_MapThroughTheCutsAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Mark(editor, 1_000, 2_000);
            editor.CutSelectionCommand.Execute(null);

            editor.SeekToResult(1_500);
            Assert.Equal(2_500, editor.PositionMs);
            Assert.Equal(1_500, editor.Timeline.PlayheadMs);
            Assert.Same(editor.Edits, editor.OutputEdits);
        });
}
