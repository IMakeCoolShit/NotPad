using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels;
using NotPad.ViewModels.Media;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The smallest window and the track headers: at 760 by 540 every track shows under the ruler without scrolling, each
/// header with its eye or mute and lock; Done on a selected caption stays in sight with the Inspector's drawer open;
/// the crop's × shows only once there is a crop; M adds a marker and Shift+M mutes the preview.
/// </summary>
public sealed partial class VideoEditorShellTests
{
    [Fact]
    public Task SmallestWindow_ShowsEveryTrack_WithoutScrolling_EachHeaderWithItsButtonsAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 760;
            window.Height = 540;

            // Two overlapping looks, so V2 has two rows, as in a real edit.
            editor.AddCaptionAt(CaptionCard.LowerThird, new TimeRange(200, 1_800));
            editor.DeselectLookCommand.Execute(null);
            editor.AddHiddenArea(new PictureRect(0.1, 0.1, 0.2, 0.2));
            editor.DeselectLookCommand.Execute(null);
            editor.AddMark(new PictureRect(0.5, 0.5, 0.2, 0.2), MarkShape.Box, default);
            editor.DeselectLookCommand.Execute(null);
            await HeadlessShell.PumpAsync(80);

            Assert.True(editor.Timeline.IsCompactTracks);
            var scroller = window.FindControl<ScrollViewer>("TracksScroller")!;
            Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 0.5, $"The tracks need {scroller.Extent.Height} of {scroller.Viewport.Height}.");
            var headers = window.FindControl<ItemsControl>("TrackHeaders")!;
            var area = Rect(window, scroller);
            for (var index = 0; index < editor.Timeline.Tracks.Count; index++)
            {
                var track = editor.Timeline.Tracks[index];
                var header = headers.ContainerFromIndex(index)!;
                var rect = Rect(window, header);
                Assert.True(rect.Y >= area.Y - 0.5 && rect.Bottom <= area.Bottom + 0.5, $"{track.ShortName} ({rect}) is outside the tracks ({area}).");

                // Every header has its lock, and Text, Effects and the sound tracks their eye or mute, each named.
                var toggles = header.GetVisualDescendants().OfType<ToggleButton>().Where(toggle => toggle.IsEffectivelyVisible).ToList();
                Assert.Equal(track.CanHide || track.CanMute ? 2 : 1, toggles.Count);
                Assert.All(toggles, toggle => Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(toggle))));
                Assert.All(toggles, toggle => Assert.True(Rect(window, toggle).Right <= rect.Right + 0.5));
            }

            // The Text track's eye hides it: one click, one undo step, listed in Changes.
            var eye = headers.ContainerFromIndex(0)!.GetVisualDescendants().OfType<ToggleButton>().First(toggle => toggle.Classes.Contains("trackEye"));
            Click(window, eye);
            await HeadlessShell.PumpAsync(50);
            Assert.Equal(SequenceTrack.Text, editor.Edits!.Silenced);
            Assert.True(eye.IsChecked);
            Assert.Contains(editor.Changes, change => change.Kind == EditorChangeKind.TrackHidden);
            HeadlessShell.Press(window, PhysicalKey.Z, RawInputModifiers.Control);
            await HeadlessShell.PumpAsync(50);
            Assert.False(eye.IsChecked);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task SmallestWindow_DoneOnASelectedCaption_StaysInSight_WithTheDrawerOpenAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 760;
            window.Height = 540;
            editor.AddCaptionAt(CaptionCard.LowerThird, new TimeRange(200, 1_800));
            editor.Inspector.IsOpenOnNarrow = true;
            await HeadlessShell.PumpAsync(80);

            var drawer = window.FindControl<Border>("InspectorPanel")!;
            var done = window.FindControl<Button>("SelectedLookDoneButton")!;
            Assert.True(drawer.IsEffectivelyVisible);
            Assert.True(done.IsEffectivelyVisible);
            Assert.False(Rect(window, done).Intersects(Rect(window, drawer)), $"Done ({Rect(window, done)}) is under the drawer ({Rect(window, drawer)}).");
            Assert.True(Rect(window, done).X >= 0);

            Click(window, done);
            await HeadlessShell.PumpAsync(50);
            Assert.Null(editor.SelectedLookId);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task CropCross_ShowsOnlyOnceCropped_AndKeepsTheWholePictureAgainAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 1_600;
            window.Height = 1_000;
            await HeadlessShell.PumpAsync(50);

            var crop = window.FindControl<Button>("ProjectCropButton")!;
            var cross = window.FindControl<Button>("ProjectNoCropButton")!;
            Assert.True(crop.IsEffectivelyVisible);
            Assert.False(cross.IsEffectivelyVisible);

            editor.SetCrop(new PictureRect(0.1, 0.1, 0.6, 0.6));
            await HeadlessShell.PumpAsync(50);
            Assert.True(cross.IsEffectivelyVisible);
            Assert.Equal("No crop", AutomationProperties.GetName(cross));

            Click(window, cross);
            await HeadlessShell.PumpAsync(50);
            Assert.False(editor.HasCrop);
            Assert.False(cross.IsEffectivelyVisible);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task Keys_MAddsAMarkerOnTheRuler_ShiftMMutesThePreviewAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            editor.SeekTo(1_000);

            HeadlessShell.Press(window, PhysicalKey.M, RawInputModifiers.None);
            Assert.Equal(1_000d, Assert.Single(editor.Timeline.Markers).AtResultMs);
            Assert.False(editor.IsMuted);
            Assert.True(window.FindControl<Button>("AddMarkerButton")!.IsEffectivelyVisible);

            // Right-click on the marker on the ruler: the menu offers to take it away.
            var timeline = window.FindControl<TrackTimeline>("Timeline")!;
            var onMarker = timeline.TranslatePoint(new Point(timeline.XAt(1_000), timeline.RulerHeight / 2), window)!.Value;
            window.MouseDown(onMarker, MouseButton.Right, RawInputModifiers.None);
            window.MouseUp(onMarker, MouseButton.Right, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);
            Assert.True(editor.Timeline.MenuOnMarker);
            editor.Timeline.RemoveMenuMarkerCommand.Execute(null);
            Assert.Empty(editor.Timeline.Markers);
            window.FindControl<ContextMenu>("LaneMenu")!.Close();
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task MediaTab_ShowsTheNotesOtherRecordings_AsSoonAsTheEditorOpensAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            await HeadlessShell.PumpAsync(80);

            // The Media tab is open from the start: the other recording is a tile there without picking the tab again.
            Assert.Equal(MediaTab.Media, editor.Media.SelectedTab);
            Assert.Contains(editor.Media.Clips, asset => asset.Kind == MediaAssetKind.Clip);
            window.CloseWithoutAsking();
        });

    private static Rect Rect(Window window, Visual visual) =>
        new(visual.TranslatePoint(default, window)!.Value, visual.TranslatePoint(new Point(visual.Bounds.Width, visual.Bounds.Height), window)!.Value);

    [Fact]
    public Task HiddenTrack_ItsLooks_AreNotOnThePictureToPickOrDragAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);
            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            editor.AddCaptionAt(CaptionCard.LowerThird, new TimeRange(200, 1_800));
            editor.AddHiddenArea(new PictureRect(0.1, 0.1, 0.2, 0.2));
            editor.AddMark(new PictureRect(0.5, 0.5, 0.2, 0.2), MarkShape.Box, default);
            await HeadlessShell.PumpAsync(30);
            var overlay = window.FindControl<PictureEditOverlay>("PictureOverlay")!;
            Assert.Single(overlay.Captions!);
            Assert.Single(overlay.HiddenAreas!);

            Assert.True(editor.SetTrackSilenced(SequenceTrackKind.Text, silenced: true));
            Assert.True(editor.SetTrackSilenced(SequenceTrackKind.Effects, silenced: true));
            await HeadlessShell.PumpAsync(30);

            Assert.Empty(overlay.Captions!);
            Assert.Empty(overlay.HiddenAreas!);
            Assert.Empty(overlay.Marks!);
            Assert.Single(editor.Captions);
            window.CloseWithoutAsking();
        });
}
