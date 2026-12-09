using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The track headers' eye and mute, the ruler's markers and a tile dropped on the player: hiding or muting a track is
/// an undo step, listed in Changes with its ×, and left out of the preview and the save alike; a marker goes where the
/// playhead is and follows its moment; a tile let go over the player lands at the playhead, as its "+" would.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task Tracks_HidingText_LeavesItOutOfPreviewAndSave_AndItsXInChangesShowsItAgainAsync() => RunAsync(
        async (editor, service) =>
        {
            await LoadAsync(editor);
            var plain = await PreviewPixelsAsync(editor);
            editor.NewCaptionText = "Summer in Lisbon";
            editor.AddTitleCardCommand.Execute(null);
            editor.DeselectLookCommand.Execute(null);
            editor.SeekTo(200);
            await TestWait.UntilAsync(() => !PreviewPixels(editor).SequenceEqual(plain), "the card in the preview");

            // The eye on V3: one undo step; the card stays in the edit but not in what is shown or saved.
            var text = editor.Timeline.TrackOf(SequenceTrackKind.Text);
            Assert.True(text.CanHide);
            text.IsSilenced = true;
            Assert.True(text.IsSilenced);
            Assert.Equal(SequenceTrack.Text, editor.Edits!.Silenced);
            Assert.Single(editor.Edits.Looks.Captions);
            Assert.Empty(editor.OutputEdits!.Looks.Captions);
            Assert.Contains("Show", text.HideToolTip, StringComparison.Ordinal);
            await TestWait.UntilAsync(() => PreviewPixels(editor).SequenceEqual(plain), "the preview without the card");

            editor.SaveCommand.Execute(null);
            await TestWait.UntilAsync(() => service.Saves.Count == 1);
            var saved = service.Saves[0].Edits;
            Assert.Empty(saved.Looks.Captions);
            Assert.True(saved.IsSameEdit(editor.OutputEdits!));
        });

    [Fact]
    public Task Tracks_HiddenOrMuted_AreListedInChanges_AndTheirXTakesThatBackAloneAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var timeline = editor.Timeline;

            Assert.True(editor.SetTrackSilenced(SequenceTrackKind.Effects, true));
            Assert.True(editor.SetTrackSilenced(SequenceTrackKind.RecordingSound, true));
            Assert.False(editor.SetTrackSilenced(SequenceTrackKind.Video, true));
            Assert.False(timeline.TrackOf(SequenceTrackKind.Video).CanHide);

            var muted = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.TrackMuted);
            Assert.Equal("Recording sound track muted", muted.Title);
            Assert.Contains(editor.Changes, change => change.Kind == EditorChangeKind.TrackHidden && change.Title == "Effects & drawings track hidden");
            Assert.True(timeline.TrackOf(SequenceTrackKind.RecordingSound).IsSilenced);
            Assert.Equal([new TimeRange(0, editor.Edits!.SourceDurationMs)], editor.OutputEdits!.Muted);
            Assert.Empty(editor.Edits.Muted);

            editor.RemoveChangeCommand.Execute(muted);
            Assert.Equal(SequenceTrack.Effects, editor.Edits!.Silenced);
            Assert.False(timeline.TrackOf(SequenceTrackKind.RecordingSound).IsSilenced);
            Assert.DoesNotContain(editor.Changes, change => change.Kind == EditorChangeKind.TrackMuted);

            // Undo brings the mute back, as it does any edit; showing the last track again leaves nothing listed.
            editor.UndoCommand.Execute(null);
            Assert.True(timeline.TrackOf(SequenceTrackKind.RecordingSound).IsSilenced);
            timeline.TrackOf(SequenceTrackKind.RecordingSound).IsSilenced = false;
            timeline.TrackOf(SequenceTrackKind.Effects).IsSilenced = false;
            Assert.Equal(SequenceTrack.None, editor.Edits!.Silenced);
            Assert.Same(editor.Edits, editor.OutputEdits);
            Assert.Empty(editor.Changes);
        });

    [Fact]
    public Task Markers_GoWhereThePlayheadIs_FollowTheirMoment_AndAreNotChangesAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            editor.SeekTo(2_000);

            timeline.AddMarkerCommand.Execute(null);
            timeline.AddMarkerCommand.Execute(null);

            var marker = Assert.Single(timeline.Markers);
            Assert.Equal((2_000d, "Marker 1"), (marker.AtResultMs, marker.Name));
            Assert.Empty(editor.Changes);
            Assert.False(editor.Edits!.HasChanges);
            Assert.Equal(VideoEditorViewModel.ADD_MARKER_TITLE, editor.ToastText);

            // A cut before it moves it earlier on the ruler: it stays on its moment of the recording.
            Mark(editor, 200, 700);
            editor.CutSelectionCommand.Execute(null);
            Assert.Equal(1_500d, Assert.Single(timeline.Markers).AtResultMs);

            // Snapping finds it; a right-click on it offers to take it away.
            Assert.Equal(1_500d, timeline.Snap(1_530, SNAPPING_PIXELS_PER_MS));
            Assert.True(timeline.OpenMenu(null, null, 1_520, 60));
            Assert.True(timeline.MenuOnMarker);
            timeline.RemoveMenuMarkerCommand.Execute(null);
            Assert.Empty(timeline.Markers);
            editor.UndoCommand.Execute(null);
            Assert.Single(timeline.Markers);
        });

    [Fact]
    public Task Markers_OnAMomentCutAway_StayInSightAtTheCut_AndCanBeRemovedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            editor.SeekTo(1_200);
            timeline.AddMarkerCommand.Execute(null);

            Mark(editor, 1_000, 2_000);
            editor.CutSelectionCommand.Execute(null);

            // It stands at the cut, hollow, and a right-click there still offers to take it away.
            var marker = Assert.Single(timeline.Markers);
            Assert.Equal((1_000d, true), (marker.AtResultMs, marker.IsInCut));
            Assert.True(timeline.OpenMenu(null, null, 1_010, 60));
            Assert.True(timeline.MenuOnMarker);

            // Brought back, it is on its own moment again.
            editor.UndoCommand.Execute(null);
            Assert.Equal((1_200d, false), (Assert.Single(timeline.Markers).AtResultMs, timeline.Markers[0].IsInCut));
        });

    [Fact]
    public Task DropOnPlayer_TextGoesAtThePlayhead_AsItsPlusWouldAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_200);
            var lowerThird = editor.Media.TextStyles.First(asset => asset.Payload is CaptionCard.LowerThird);

            Assert.True(await editor.Media.DropOnPlayerAsync(lowerThird));

            var caption = Assert.Single(editor.Edits!.Looks.Captions);
            Assert.Equal(1_200, caption.Shown.StartMs);
        });

    /// <summary>The preview's pixels once it has settled.</summary>
    private static async Task<byte[]> PreviewPixelsAsync(VideoEditorViewModel editor)
    {
        await TestWait.UntilAsync(() => editor.Preview != null);
        return PreviewPixels(editor);
    }

    private static byte[] PreviewPixels(VideoEditorViewModel editor)
    {
        if (editor.Preview is not Bitmap bitmap)
        {
            return [];
        }

        var size = bitmap.PixelSize;
        var stride = size.Width * 4;
        var pixels = new byte[stride * size.Height];
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            bitmap.CopyPixels(new PixelRect(size), pinned.AddrOfPinnedObject(), pixels.Length, stride);
        }
        finally
        {
            pinned.Free();
        }

        return pixels;
    }
}
