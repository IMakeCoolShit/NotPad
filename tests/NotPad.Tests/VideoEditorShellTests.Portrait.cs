using Avalonia;
using Avalonia.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The editor in a portrait window, as on a tall screen or a window snapped to a third: it may be that narrow, and the
/// top bar's Export and the timeline's zoom stay on screen instead of running off the right edge.
/// </summary>
public sealed partial class VideoEditorShellTests
{
    [Theory]
    [InlineData(600, 1_066)]
    [InlineData(540, 960)]
    public Task PortraitWindow_KeepsExportAndTheTimelineZoomOnScreenAsync(int width, int height) =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = await ActiveNoteAsync(viewModel);
            var original = await AddNxrecAsync(services, noteId);
            await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);

            var (window, _) = await OpenFromTileAsync(viewModel, original.Id);
            window.Width = width;
            window.Height = height;
            await HeadlessShell.PumpAsync(100);

            Assert.Equal(width, window.ClientSize.Width, 1);
            var root = window.FindControl<Panel>("Root")!;
            Assert.Contains("narrow", root.Classes);
            foreach (var name in (string[])["ExportButton", "CloseButton", "ZoomOutButton", "ZoomInButton", "ZoomFitButton"])
            {
                var button = window.FindControl<Button>(name)!;
                Assert.True(button.IsEffectivelyVisible, name);
                var right = button.TranslatePoint(new Point(button.Bounds.Width, 0), window)!.Value.X;
                Assert.True(right <= window.ClientSize.Width, $"{name} ends at {right}, past the window's {window.ClientSize.Width}.");
            }

            // The title gives way to the buttons, not the other way round.
            var title = window.FindControl<TextBlock>("ProjectTitle")!;
            var export = window.FindControl<Button>("ExportButton")!;
            Assert.True(title.TranslatePoint(new Point(title.Bounds.Width, 0), window)!.Value.X <= export.TranslatePoint(default, window)!.Value.X);
            window.CloseWithoutAsking();
        });
}
