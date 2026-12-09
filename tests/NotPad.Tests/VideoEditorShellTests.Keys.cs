using Avalonia.Controls;
using Avalonia.Input;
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
