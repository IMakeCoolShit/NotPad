using Avalonia.Controls;
using Avalonia.VisualTree;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The player's transport on a laptop: at 1280 by 720 (a 1080p screen at 150%), with a cut so the result clock shows
/// and sound so the volume shows, every control under the picture keeps its own room, the play button never covered;
/// down to the smallest window the editor opens at, the play button stays in sight; on a full-size window nothing is dropped.
/// </summary>
public sealed partial class VideoEditorShellTests
{
    [Theory]
    [InlineData(1_280, 720)]
    [InlineData(1_366, 768)]
    [InlineData(1_100, 700)]
    [InlineData(1_000, 640)]
    [InlineData(1_024, 600)]
    [InlineData(760, 540)]
    [InlineData(1_920, 1_080)]
    public Task Transport_OnALaptopWindow_WithResultClockAndVolume_NoControlCoversAnotherAsync(int width, int height) =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            if (TestFfmpeg.Path == null)
            {
                return;
            }

            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddMp4Async(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = width;
            window.Height = height;
            await HeadlessShell.SettleUntilAsync(() => editor.CanMute);

            // A cut, so the playhead's place in the result shows beside the clock.
            editor.SeekTo(500);
            editor.MarkInCommand.Execute(null);
            editor.SeekTo(1_000);
            editor.MarkOutCommand.Execute(null);
            editor.CutSelectionCommand.Execute(null);
            editor.SeekTo(2_000);
            await HeadlessShell.PumpAsync(100);
            Assert.True(editor.ShowRecordingPosition);

            var bar = window.FindControl<Border>("TransportBar")!;
            var area = Rect(window, bar);
            var controls = bar.GetVisualDescendants().OfType<Control>()
                .Where(control => control is Button or ComboBox or Slider or TextBlock && control.IsEffectivelyVisible && control.Bounds.Width > 0)
                .Where(control => !control.GetVisualAncestors().TakeWhile(ancestor => ancestor != bar).Any(ancestor => ancestor is Button or ComboBox or Slider))
                .Select(control => (Control: control, Rect: Rect(window, control)))
                .ToList();
            Assert.Contains(controls, item => item.Control.Name == "PlayButton");
            foreach (var (control, rect) in controls)
            {
                Assert.True(rect.X >= area.X - 0.5 && rect.Right <= area.Right + 0.5, $"{Describe(control)} ({rect}) runs out of the transport ({area}).");
            }

            for (var first = 0; first < controls.Count; first++)
            {
                for (var second = first + 1; second < controls.Count; second++)
                {
                    var overlap = controls[first].Rect.Intersect(controls[second].Rect);
                    Assert.True(
                        overlap.Width < 1 || overlap.Height < 1,
                        $"{Describe(controls[first].Control)} ({controls[first].Rect}) and {Describe(controls[second].Control)} ({controls[second].Rect}) overlap at {width}x{height}.");
                }
            }

            // A full-size window has the room: nothing is given up there.
            Assert.True(width < 1_600 || window.FindControl<Slider>("VolumeSlider")!.IsEffectivelyVisible, "The volume was dropped on a full-size window.");
            window.CloseWithoutAsking();
        });

    private static string Describe(Control control) =>
        control.Name ?? (control as TextBlock)?.Text ?? control.GetType().Name;
}
