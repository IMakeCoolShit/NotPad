using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using NotPad.Core;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The viewer's placement through the real shell: a minimised viewer has no placement of its own to give.</summary>
public sealed class ViewerBoundsShellTests
{
    [Fact]
    public Task Viewer_ClosedWhileMinimised_KeepsItsLastPlacementAsync() =>
        HeadlessShell.RunAsync(async (window, _, services) =>
        {
            ViewerWindow? opened = null;
            void Capture(ViewerWindow viewer, RoutedEventArgs _) => opened = viewer;
            using var subscription = Window.WindowOpenedEvent.AddClassHandler<ViewerWindow>(Capture);

            IMainWindowView view = window;
            using ViewerWindowViewModel viewer = new(
                services.FileStore, services.Codec, services.Attachments, services.Thumbnails,
                _ => Task.CompletedTask, null, (_, _) => Task.CompletedTask, new ScriptedDialogs(), NullLogSink.Instance);
            await view.ShowViewerAsync(viewer);
            await HeadlessShell.SettleUntilAsync(() => opened != null);

            opened!.Position = new PixelPoint(120, 80);
            opened.Width = 700;
            opened.Height = 500;
            await HeadlessShell.PumpAsync(50);
            var placed = view.ReadViewerBounds();

            opened.WindowState = WindowState.Minimized;
            opened.Close();
            await HeadlessShell.PumpAsync(50);

            var kept = view.ReadViewerBounds();
            Assert.NotNull(placed);
            Assert.NotNull(kept);
            Assert.Equal((placed.X, placed.Y, placed.Width, placed.Height), (kept.X, kept.Y, kept.Width, kept.Height));
        });
}
