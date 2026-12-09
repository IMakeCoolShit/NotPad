using Avalonia.Controls;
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
/// The editor's keys give way where another control owns them: a list reached by Tab keeps its arrows, a button
/// reached by Tab presses on Space, and the Export dialog's controls keep every key, so nothing changes behind it.
/// </summary>
public sealed partial class VideoEditorShellTests
{
    [Fact]
    public Task Keys_WithExportOpen_LeaveTheTimelineBehindItAloneAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            editor.SeekTo(1_000);
            editor.OpenExportCommand.Execute(null);
            await HeadlessShell.PumpAsync(50);
            var before = editor.Edits;

            var shapes = window.FindControl<ListBox>("ShapeChoices")!;
            shapes.Focus(NavigationMethod.Tab);
            HeadlessShell.Press(window, PhysicalKey.ArrowDown, RawInputModifiers.None);
            HeadlessShell.Press(window, PhysicalKey.ArrowRight, RawInputModifiers.None);
            HeadlessShell.Press(window, PhysicalKey.S, RawInputModifiers.None);
            HeadlessShell.Press(window, PhysicalKey.M, RawInputModifiers.None);

            Assert.Equal(1_000, editor.PositionMs);
            Assert.Same(before, editor.Edits);
            Assert.Empty(editor.Timeline.Markers);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task Keys_TheEffectsTiles_AreReachedByTab_AndEnterOrSpaceAddsOneAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 1_000;
            window.Height = 640;
            await HeadlessShell.PumpAsync(50);
            await OpenMediaTabAsync(window, "Effects");
            var tiles = window.FindControl<ItemsControl>("MediaTiles")!;

            // From the media panel's rail, Tab walks on into the tiles.
            var rail = window.FindControl<ListBox>("MediaRail")!;
            Assert.True(rail.ContainerFromIndex(rail.SelectedIndex)!.Focus(NavigationMethod.Tab));
            Control? focused = null;
            for (var step = 0; step < 12 && focused?.FindAncestorOfType<ItemsControl>() != tiles; step++)
            {
                HeadlessShell.Press(window, PhysicalKey.Tab, RawInputModifiers.None);
                focused = window.FocusManager?.GetFocusedElement() as Control;
            }

            Assert.NotNull(focused);
            Assert.Same(tiles, focused.FindAncestorOfType<ItemsControl>());
            Assert.Equal(MediaAssetKind.Blur, (focused.DataContext as MediaAssetViewModel)?.Kind);

            // Space on it adds it, as a click on its "+" does: the blur starts drawing over the picture, and nothing plays.
            HeadlessShell.Press(window, PhysicalKey.Space, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => editor.PictureMode == PictureEditMode.Hide);
            Assert.False(editor.IsPlaying);
            editor.PictureMode = PictureEditMode.None;
            await HeadlessShell.PumpAsync(20);

            // Tab on to the next tile, and Enter adds that one.
            HeadlessShell.Press(window, PhysicalKey.Tab, RawInputModifiers.None);
            focused = window.FocusManager?.GetFocusedElement() as Control;
            Assert.Equal(MediaAssetKind.BlackBox, (focused?.DataContext as MediaAssetViewModel)?.Kind);
            HeadlessShell.Press(window, PhysicalKey.Enter, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => editor.PictureMode == PictureEditMode.Hide);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task Keys_OnAListReachedByTab_MoveTheList_NotThePlayheadAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = 760;
            window.Height = 540;
            await HeadlessShell.PumpAsync(80);
            editor.SeekTo(1_000);

            var rail = window.FindControl<ListBox>("MediaRail")!;
            var first = rail.SelectedIndex;
            Assert.True(rail.ContainerFromIndex(Math.Max(first, 0))!.Focus(NavigationMethod.Tab));
            HeadlessShell.Press(window, PhysicalKey.ArrowDown, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(20);

            Assert.Equal(1_000, editor.PositionMs);
            Assert.NotEqual(first, rail.SelectedIndex);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task Keys_DSelectsTheClipUnderThePlayhead_AndTheMenuKeyOpensItsMenuAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            editor.SeekTo(1_000);
            HeadlessShell.Press(window, PhysicalKey.S, RawInputModifiers.None);
            editor.SeekTo(500);

            HeadlessShell.Press(window, PhysicalKey.D, RawInputModifiers.None);
            Assert.Equal(new TimeRange(0, 1_000), editor.Timeline.SelectedClip?.Part?.Source);
            Assert.Equal(SequenceTrackKind.Video, editor.Timeline.SelectedClip!.Item.Track);

            // The menu key (Shift+F10 on Windows) on the focused timeline: the selected clip's menu, as a right-click on it opens.
            var timeline = window.FindControl<TrackTimeline>("Timeline")!;
            Assert.True(timeline.Focus(NavigationMethod.Tab));
            Assert.True(timeline.IsFocusVisible);
            var armed = 0;
            timeline.MenuRequested += (_, _) => armed++;
            HeadlessShell.Press(window, PhysicalKey.ContextMenu, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(50);
            var menu = window.FindControl<ContextMenu>("LaneMenu")!;
            Assert.Equal(1, armed);
            Assert.True(menu.IsOpen);
            Assert.Equal(new TimeRange(0, 1_000), editor.Timeline.SelectedClip?.Part?.Source);
            menu.Close();

            // Delete removes it, V1 closing up.
            HeadlessShell.Press(window, PhysicalKey.Delete, RawInputModifiers.None);
            Assert.Equal([new TimeRange(1_000, DURATION_MS)], editor.Edits!.Kept);
            window.CloseWithoutAsking();
        });

    [Fact]
    public Task Space_OnAButtonReachedByTab_PressesIt_ButAfterAClickStillPlaysAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            editor.SeekTo(1_000);
            var marker = window.FindControl<Button>("AddMarkerButton")!;

            Assert.True(marker.Focus(NavigationMethod.Tab));
            Assert.Same(marker, window.FocusManager!.GetFocusedElement());
            Assert.Contains(":focus-visible", marker.Classes);
            Assert.True(NotPad.Views.VideoEditorWindow.OwnsKey(marker, Key.Space));
            Assert.False(editor.IsPlaying);
            HeadlessShell.Press(window, PhysicalKey.Space, RawInputModifiers.None);
            await HeadlessShell.PumpAsync(20);
            Assert.False(editor.IsPlaying);
            Assert.Single(editor.Timeline.Markers);

            // Focus from a click: Space is the editor's again, and plays.
            window.FindControl<Button>("PlayButton")!.Focus(NavigationMethod.Tab);
            Assert.True(marker.Focus(NavigationMethod.Pointer));
            Assert.DoesNotContain(":focus-visible", marker.Classes);
            Assert.False(marker.IsPressed);
            HeadlessShell.Press(window, PhysicalKey.Space, RawInputModifiers.None);
            Assert.True(editor.IsPlaying);
            Assert.Single(editor.Timeline.Markers);
            window.CloseWithoutAsking();
        });
}
