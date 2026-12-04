using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The image viewer's zoom buttons.</summary>
public sealed class ImageViewerViewModelTests
{
    private const int EDGE = 16;
    private const int LARGE_EDGE = 2000;
    private const int WINDOW_EDGE = 600;
    private const int PAN_DISTANCE = 20;
    private const double FITTED = 0.4d;
    private const double PRECISION = 1e-9d;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task ZoomOut_InFitMode_StepsDownFromTheFittedScaleAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                using var viewer = CreateViewer();

                // A 4K picture fitted at 40%: zoom out used to start from the stale 100% and jump to 80%.
                viewer.ZoomOutCommand.Execute(null);

                Assert.False(viewer.IsFitToWindow);
                Assert.Equal(FITTED / 1.25d, viewer.Zoom, PRECISION);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task ZoomIn_InFitMode_StepsUpFromTheFittedScaleAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                using var viewer = CreateViewer();

                viewer.ZoomInCommand.Execute(null);

                Assert.Equal(FITTED * 1.25d, viewer.Zoom, PRECISION);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task ImageViewerView_ReportsTheScaleItFitsThePictureAtAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                using ImageViewerViewModel viewer = new(
                    new WriteableBitmap(new PixelSize(LARGE_EDGE, LARGE_EDGE), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul));
                Window window = new() { Width = WINDOW_EDGE, Height = WINDOW_EDGE, Content = new ImageViewerView { DataContext = viewer } };
                window.Show();
                Dispatcher.UIThread.RunJobs();

                Assert.InRange(viewer.FittedScale, 0.01d, (double)WINDOW_EDGE / LARGE_EDGE);

                window.Close();
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task Pan_InFitMode_KeepsTheFittedScaleAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                using ImageViewerViewModel viewer = new(
                    new WriteableBitmap(new PixelSize(LARGE_EDGE, LARGE_EDGE), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul));
                Window window = new() { Width = WINDOW_EDGE, Height = WINDOW_EDGE, Content = new ImageViewerView { DataContext = viewer } };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var fitted = viewer.FittedScale;

                // Dragging used to leave fit mode at the stale 100% zoom, so the picture jumped.
                Point centre = new(WINDOW_EDGE / 2, WINDOW_EDGE / 2);
                window.MouseDown(centre, MouseButton.Left);
                window.MouseMove(centre + new Point(PAN_DISTANCE, PAN_DISTANCE));
                window.MouseUp(centre + new Point(PAN_DISTANCE, PAN_DISTANCE), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                Assert.False(viewer.IsFitToWindow);
                Assert.Equal(fitted, viewer.Zoom, PRECISION);

                window.Close();
                return true;
            },
            CancellationToken.None);

    private static ImageViewerViewModel CreateViewer() =>
        new(new WriteableBitmap(new PixelSize(EDGE, EDGE), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul))
        {
            FittedScale = FITTED
        };
}
