using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Timeline;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// What the independent review of the timeline found: a trim let go where the edge is drawn changes nothing next to a
/// transition; one piece of a caption over a cut trims or moves the whole caption, not just itself; separate drags are
/// separate undo steps; a locked V1 refuses a split and a cut of the marks; the ruler's end on a reordered edit is the
/// end; the playhead moves without drawing the tracks again; and words on the accent follow the theme.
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
    public Task Gauntlet_ACaptionOverACut_StaysOneClip_ThatTrimsAndMovesAsAWholeAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Assert.True(editor.AddCaptionAt(CaptionCard.None, new TimeRange(500, 2_500)));
            var timeline = editor.Timeline;
            var id = timeline.SelectedClip!.Id;
            Mark(editor, 1_000, 1_500);
            editor.CutSelectionCommand.Execute(null);
            TimelineClipViewModel Clip() => Assert.Single(timeline.TrackOf(SequenceTrackKind.Text).Clips, clip => clip.Id == id);
            TimeRange Shown() => editor.Edits!.Looks.Captions.Single().Shown;

            // The cut under it moves nothing: it is a timeline item, one clip, still 0.5–2.5 s.
            Assert.Equal(new TimeRange(500, 2_500), Shown());
            Assert.Equal(new TimeRange(500, 2_500), Clip().Item.Result);

            Assert.True(timeline.TrimClip(Clip(), ClipEdge.End, 1_200));
            Assert.Equal(new TimeRange(500, 1_200), Shown());

            Assert.True(timeline.MoveClip(Clip(), 600));
            Assert.Equal(new TimeRange(600, 1_300), Shown());

            editor.UndoCommand.Execute(null);
            editor.UndoCommand.Execute(null);
            Assert.Equal(new TimeRange(500, 2_500), Shown());
            editor.RedoCommand.Execute(null);
            editor.RedoCommand.Execute(null);
            Assert.Equal(new TimeRange(600, 1_300), Shown());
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

    [Fact]
    public Task Gauntlet_TheEditPointKeys_StopAtMarkersAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_200);
            editor.Timeline.AddMarkerCommand.Execute(null);
            editor.SeekTo(0);

            editor.NextEditPointCommand.Execute(null);
            Assert.Equal(1_200, editor.PositionMs);
            editor.NextEditPointCommand.Execute(null);
            editor.PreviousEditPointCommand.Execute(null);
            Assert.Equal(1_200, editor.PositionMs);
        });

    [Fact]
    public Task Gauntlet_ThePlayheadMoving_DoesNotDrawTheTracksAgainAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            using (window.CaptureRenderedFrame())
            {
            }

            var drawn = control.TrackRedraws;
            Assert.True(drawn > 0);
            for (var ms = 100; ms < 2_000; ms += 100)
            {
                editor.SeekTo(ms);
                Dispatcher.UIThread.RunJobs();
                using (window.CaptureRenderedFrame())
                {
                }
            }

            Assert.Equal(drawn, control.TrackRedraws);
        });

    [Fact]
    public Task Gauntlet_WordsOnTheAccent_FollowTheLightThemeAsync() => RunTrackAsync(
        (window, control, _) =>
        {
            window.RequestedThemeVariant = ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();

            Assert.True(control.TryFindResource(TrackTimeline.ON_ACCENT_BRUSH_KEY, control.ActualThemeVariant, out var resource));
            Assert.Equal(((ISolidColorBrush)resource!).Color, ((ISolidColorBrush)control.OnAccentBrush).Color);
            Assert.Equal(Colors.White, ((ISolidColorBrush)control.OnAccentBrush).Color);
        });

    [Fact]
    public Task Gauntlet_TheFirstClipsStart_AndTheLastClipsEnd_DraggedOutward_BringFootageBackAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            var timeline = editor.Timeline;
            timeline.IsSnapping = false;
            var first = timeline.TrackOf(SequenceTrackKind.Video).Clips[0];
            var start = ClipEdgePoint(window, control, first, ClipEdge.Start);
            Drag(window, start, start.WithX(start.X - (control.XAt(300) - control.XAt(0))));

            Assert.InRange(editor.Edits!.Kept[0].StartMs, 150, 250);

            var last = timeline.TrackOf(SequenceTrackKind.Video).Clips[^1];
            var end = ClipEdgePoint(window, control, last, ClipEdge.End);
            Drag(window, end, end.WithX(end.X + (control.XAt(300) - control.XAt(0))));

            Assert.InRange(editor.Edits!.Kept[^1].EndMs, 2_750, 2_850);
        },
        EditDecisionList.Whole(DURATION_MS).Cut(0, 500).Cut(2_500, DURATION_MS));

    [Fact]
    public Task Gauntlet_AGapBroughtBackUpToTheNextPart_KeepsAMovedOrderAsync() => RunAsync(
        async (editor, service) =>
        {
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS).Cut(1_000, 2_000).MovePart(new TimeRange(2_000, DURATION_MS), 0);
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            var part = timeline.TrackOf(SequenceTrackKind.Video).Clips.Single(clip => clip.Part?.Source == new TimeRange(0, 1_000));

            Assert.True(timeline.TrimClip(part, ClipEdge.End, part.Item.Result.EndMs + 1_500));

            Assert.Equal([new TimeRange(2_000, DURATION_MS), new TimeRange(0, 2_000)], editor.Edits!.PartOrder);
        });

    [Fact]
    public Task Gauntlet_ALockedV1_RefusesT_AndLetsGoOfASelectedAimAsync() => RunAsync(
        async (editor, service) =>
        {
            var aim = Guid.NewGuid();
            var kept = EditDecisionList.Whole(DURATION_MS);
            service.KeptEdit = kept.WithLooks(kept.Looks.WithAim(new FrameAim(aim, 1_000, 0.3)));
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            timeline.SelectKeyframe(aim);
            Assert.Equal(aim, timeline.SelectedKeyframeId);

            timeline.TrackOf(SequenceTrackKind.Video).IsLocked = true;
            Assert.Null(timeline.SelectedKeyframeId);

            Mark(editor, 500, 1_000);
            Assert.False(editor.TrimToSelectionCommand.CanExecute(null));
            timeline.TrackOf(SequenceTrackKind.Video).IsLocked = false;
            Assert.True(editor.TrimToSelectionCommand.CanExecute(null));
        });

    [Fact]
    public Task Gauntlet_ALookOnALockedTrack_CanNotBePickedOrMovedOnThePictureAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.AddHiddenArea(new PictureRect(0.1, 0.1, 0.2, 0.2));
            var id = editor.HiddenAreas[0].Id;
            editor.SelectLook(null);
            editor.Timeline.TrackOf(SequenceTrackKind.Effects).IsLocked = true;

            editor.SelectLook(id);
            Assert.Null(editor.SelectedLookId);

            editor.MoveLook(id, new PictureRect(0.5, 0.5, 0.2, 0.2));
            Assert.Equal(new PictureRect(0.1, 0.1, 0.2, 0.2), editor.HiddenAreas[0].Area);
        });

    [Fact]
    public Task Gauntlet_Link_LeavesTheVoicesOnALockedA3WhereTheyAreAsync() => RunAsync(
        async (editor, service) =>
        {
            var voice = new VoiceOver(Guid.NewGuid(), "voice.wav", "Voice", 300, 2_500);
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS).Split(1_000).Split(2_000).WithVoice(voice);
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            timeline.TrackOf(SequenceTrackKind.Voice).IsLocked = true;

            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Clips[1]);
            timeline.RippleDeleteCommand.Execute(null);

            Assert.Equal(2, timeline.TrackOf(SequenceTrackKind.Video).Clips.Count);
            Assert.Equal(2_500, Assert.Single(editor.Edits!.Voices).AtResultMs);
        });

    [Fact]
    public Task Gauntlet_TheTracksColours_AreTheThemesAsync() => RunTrackAsync(
        (_, control, _) =>
        {
            foreach (var (kind, key) in new[]
            {
                (SequenceTrackKind.Text, TrackTimeline.TEXT_TRACK_BRUSH_KEY),
                (SequenceTrackKind.Effects, TrackTimeline.EFFECTS_TRACK_BRUSH_KEY),
                (SequenceTrackKind.RecordingSound, TrackTimeline.SOUND_TRACK_BRUSH_KEY),
                (SequenceTrackKind.Music, TrackTimeline.MUSIC_TRACK_BRUSH_KEY),
                (SequenceTrackKind.Voice, TrackTimeline.VOICE_TRACK_BRUSH_KEY),
            })
            {
                Assert.True(control.TryFindResource(key, control.ActualThemeVariant, out var resource), key);
                Assert.Equal(((ISolidColorBrush)resource!).Color, control.TrackColor(kind));
            }
        });

    [Fact]
    public Task Gauntlet_AMarkerAddedAfterOneIsRemoved_HasANameOfItsOwnAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            foreach (var at in new[] { 500, 1_000 })
            {
                editor.SeekTo(at);
                timeline.AddMarkerCommand.Execute(null);
            }

            timeline.RemoveMarkerCommand.Execute(timeline.Markers[0]);
            editor.SeekTo(1_500);
            timeline.AddMarkerCommand.Execute(null);

            Assert.Equal(["Marker 2", "Marker 3"], editor.Edits!.Markers.Select(marker => marker.Name));
        });

    [Fact]
    public Task Gauntlet_TrackLocks_AreKeptWithTheEdit_AndOpenLockedAgainAsync() => RunAsync(
        async (editor, service) =>
        {
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS).Cut(0, 500);
            service.KeptLockedTracks = [SequenceTrackKind.Voice];
            await LoadAsync(editor);
            Assert.True(editor.Timeline.TrackOf(SequenceTrackKind.Voice).IsLocked);

            editor.Timeline.TrackOf(SequenceTrackKind.Text).IsLocked = true;
            editor.Dispose();

            Assert.Equal([SequenceTrackKind.Text, SequenceTrackKind.Voice], service.LastLockedTracks.Order());
        });

    [Fact]
    public Task Gauntlet_LockingATrack_IsAnUndoStep_AndOpeningLockedIsNotAsync() => RunAsync(
        async (editor, service) =>
        {
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS).Cut(0, 500);
            service.KeptLockedTracks = [SequenceTrackKind.Voice];
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            var text = timeline.TrackOf(SequenceTrackKind.Text);
            var resumed = editor.UndoToolTip;

            text.IsLocked = true;
            Assert.Contains("Lock the Text track", editor.UndoToolTip, StringComparison.Ordinal);

            // An edit after it, undone, leaves the lock; undone once more, the track is unlocked; redone, locked again.
            Mark(editor, 1_000, 1_500);
            editor.CutSelectionCommand.Execute(null);
            editor.UndoCommand.Execute(null);
            Assert.True(text.IsLocked);
            editor.UndoCommand.Execute(null);
            Assert.False(text.IsLocked);
            Assert.Equal(resumed, editor.UndoToolTip);
            editor.RedoCommand.Execute(null);
            Assert.True(text.IsLocked);

            // Unlocking is a step too; the lock the edit was opened with is not taken back by undo.
            text.IsLocked = false;
            Assert.Contains("Unlock the Text track", editor.UndoToolTip, StringComparison.Ordinal);
            while (editor.UndoCommand.CanExecute(null))
            {
                editor.UndoCommand.Execute(null);
            }

            Assert.True(timeline.TrackOf(SequenceTrackKind.Voice).IsLocked);
            Assert.False(text.IsLocked);
        });

    [Fact]
    public Task Gauntlet_UndoPressedMidDrag_LeavesTheReleaseActingOnNothingAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            SplitIntoThree(editor);
            Dispatcher.UIThread.RunJobs();
            editor.Timeline.IsSnapping = false;
            var middle = editor.Timeline.TrackOf(SequenceTrackKind.Video).Clips[1];
            var edge = ClipEdgePoint(window, control, middle, ClipEdge.End);
            var to = edge.WithX(edge.X - (control.XAt(2_000) - control.XAt(1_500)));

            window.MouseDown(edge, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(to, RawInputModifiers.LeftMouseButton);
            editor.UndoCommand.Execute(null);
            editor.UndoCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            window.MouseUp(to, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Equal([new TimeRange(0, DURATION_MS)], editor.Edits!.Kept);
        });

    [Fact]
    public Task Gauntlet_PlusOnALockedTrack_SaysWhyNothingWasAddedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var track = editor.Timeline.TrackOf(SequenceTrackKind.Text);
            track.IsLocked = true;

            await editor.Media.AddCommand.ExecuteAsync(editor.Media.TextStyles[0]);

            Assert.Empty(editor.Edits!.Looks.Captions);
            Assert.Contains(track.Name, editor.ToastText, StringComparison.Ordinal);
            Assert.Contains("locked", editor.ToastText, StringComparison.Ordinal);
        });
}
