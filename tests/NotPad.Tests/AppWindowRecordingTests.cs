using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using NotPad.Core.Capture;
using NotPad.Core.Recording;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>"Record: NotPad window only": frames drawn from NotPad's own windows, never read from the screen.</summary>
public sealed class AppWindowRecordingTests
{
    private const int FRAMES_PER_SECOND = 10;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task RecordingTheShell_WritesItsTypingIntoAnNxrecOfTheWindowsSizeAsync() =>
        HeadlessShell.RunAsync(
            async (window, viewModel, services) =>
            {
                var factory = ((IMainWindowView)window).CreateAppWindowCapture();
                var noteId = viewModel.SelectedTab!.Id;

                var session = await services.Capture.StartAppWindowRecordingAsync(
                    noteId, new RecordingOptions { FramesPerSecond = FRAMES_PER_SECOND }, delaySeconds: 0, factory);

                await HeadlessShell.PumpAsync(400);
                foreach (var letter in "Hello from NotPad")
                {
                    window.KeyTextInput(letter.ToString());
                    await HeadlessShell.PumpAsync(60);
                }

                await HeadlessShell.PumpAsync(400);
                var result = await session.StopAsync();
                await session.DisposeAsync();

                Assert.True(result.IsCommitted);
                Assert.Equal(".nxrec", Path.GetExtension(result.FileName));
                // A window under Full HD is recorded at Full HD, its shape kept.
                Assert.Equal(1696, result.Width);
                Assert.Equal(1080, result.Height);

                using var reader = RecordingReader.OpenFile(services.FileStore.GetFullPath(result.FileName));
                Assert.True(reader.IsFinalized);

                // The typing changed the picture, so more than one distinct frame was kept.
                Assert.True(reader.FrameCount >= 3, $"Only {reader.FrameCount} frames were written.");

                using var first = services.Codec.Decode(reader.ReadFramePayload(0));
                using var last = services.Codec.Decode(reader.ReadFramePayload(reader.FrameCount - 1));
                Assert.Equal(1696, first.Width);
                Assert.True(CountDifferentPixels(first, last) > 200, "The typed text never reached the recording.");
            });

    [Fact]
    public Task AWindowOfAnotherSize_IsFittedIntoTheFrameNotCroppedAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                Window window = new() { Width = 400, Height = 400, Background = Brushes.White };
                window.Show();
                try
                {
                    using AppWindowFrameRenderer renderer = new(() => window, new PixelSize(800, 400));
                    using CapturedFrame frame = new(800, 400, 800 * CapturedFrame.BYTES_PER_PIXEL);
                    renderer.RenderInto(frame);

                    // Centre is the white window; the far left and right are the dark surround.
                    Assert.Equal(0xFFFFFFFFu, ReadPixel(frame, 400, 200));
                    Assert.Equal(AppWindowFrameRenderer.BACKGROUND_COLOR, ReadPixel(frame, 10, 200));
                    Assert.Equal(AppWindowFrameRenderer.BACKGROUND_COLOR, ReadPixel(frame, 790, 200));
                    Assert.Equal(0xFFFFFFFFu, ReadPixel(frame, 210, 200));
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task NoWindowToDraw_GivesTheSurroundNotAnotherAppAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                using AppWindowFrameRenderer renderer = new(() => null, new PixelSize(64, 32));
                using CapturedFrame frame = new(64, 32, 64 * CapturedFrame.BYTES_PER_PIXEL);
                renderer.RenderInto(frame);

                Assert.Equal(AppWindowFrameRenderer.BACKGROUND_COLOR, ReadPixel(frame, 0, 0));
                Assert.Equal(AppWindowFrameRenderer.BACKGROUND_COLOR, ReadPixel(frame, 63, 31));
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task CaptureFromAWorkerThread_DrawsOnTheUiThreadAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                Window window = new() { Width = 120, Height = 81, Background = Brushes.White };
                window.Show();
                try
                {
                    AppWindowCaptureFactory factory = new(() => window, window);

                    // A tiny window is enlarged at most three times; odd sides are rounded down to even ones.
                    Assert.Equal(new PixelSize(360, 242), factory.FrameSize);

                    var pixel = await Task.Run(() =>
                    {
                        using var capture = factory.Create(CaptureIntent.Recording);
                        Assert.True(capture.IsSupported);
                        Assert.Equal(new CaptureRegion(0, 0, 360, 242), capture.GetVirtualScreenBounds());
                        using var frame = capture.Capture(new CaptureRegion(10, 10, 20, 20));
                        Assert.Equal(20, frame.Width);
                        return ReadPixel(frame, 5, 5);
                    });

                    Assert.Equal(0xFFFFFFFFu, pixel);
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    [Fact]
    public void FrameSize_IsAtLeastFullHd()
    {
        Assert.Equal(new PixelSize(1920, 1080), AppWindowCaptureFactory.FrameSizeFor(new PixelSize(1280, 720)));
        Assert.Equal(new PixelSize(2560, 1440), AppWindowCaptureFactory.FrameSizeFor(new PixelSize(2560, 1440)));
    }

    [Fact]
    public Task TextDrawnAfterAClip_ReachesAnEnlargedFrameOnItsLineAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                // The note editor clips each line, pops the clip, then draws the line's text. Drawn into a bitmap of a
                // higher DPI, that text came out twice as large and off its line, so recordings showed every note empty.
                Window window = new() { Width = 200, Height = 100, Background = Brushes.White, Content = new ClipThenText() };
                window.Show();
                try
                {
                    using AppWindowFrameRenderer renderer = new(() => window, new PixelSize(600, 300));
                    using CapturedFrame frame = new(600, 300, 600 * CapturedFrame.BYTES_PER_PIXEL);
                    renderer.RenderInto(frame);

                    // The text's band (y 10 to 30 in the window, so 30 to 90 in the frame) has black glyph pixels;
                    // the band below it, where text scaled twice would land, stays white.
                    Assert.True(CountDarkPixels(frame, 0, 600, 30, 90) > 100, "The text never reached the frame.");
                    Assert.Equal(0, CountDarkPixels(frame, 0, 600, 120, 300));
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task ASmallWindow_IsDrawnSharp_NotStretchedAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                // One-pixel black lines on white: stretched, they would smear into grey; drawn at the frame's scale, they stay black.
                var lines = new Avalonia.Controls.Shapes.Rectangle { Width = 1, Height = 100, Fill = Brushes.Black, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
                Window window = new() { Width = 200, Height = 100, Background = Brushes.White, Content = lines };
                window.Show();
                try
                {
                    using AppWindowFrameRenderer renderer = new(() => window, new PixelSize(600, 300));
                    using CapturedFrame frame = new(600, 300, 600 * CapturedFrame.BYTES_PER_PIXEL);
                    renderer.RenderInto(frame);

                    Assert.Equal(0xFF000000u, ReadPixel(frame, 1, 150));
                    Assert.Equal(0xFFFFFFFFu, ReadPixel(frame, 4, 150));
                }
                finally
                {
                    window.Close();
                }

                return true;
            },
            CancellationToken.None);

    [Fact]
    public void Fit_KeepsTheShapeAndCentres()
    {
        var fitted = AppWindowFrameRenderer.Fit(new Size(400, 400), new Size(800, 400));

        Assert.Equal(new Rect(200, 0, 400, 400), fitted);
        Assert.Equal(default, AppWindowFrameRenderer.Fit(new Size(0, 10), new Size(800, 400)));
    }

    [Fact]
    public Task RecordedWindow_FollowsTheNotPadWindowInFrontAsync() =>
        HeadlessShell.RunAsync(
            (window, _, _) =>
            {
                window.Activate();
                Dispatcher.UIThread.RunJobs();
                Assert.Same(window, window.PickRecordedWindow(window));

                // A window that is not NotPad's is never picked, even when it was the last answer.
                Window stranger = new();
                Assert.Same(window, window.PickRecordedWindow(stranger));
                return Task.CompletedTask;
            });

    private static int CountDarkPixels(CapturedFrame frame, int left, int right, int top, int bottom)
    {
        var dark = 0;
        for (var y = top; y < bottom; y++)
        {
            for (var x = left; x < right; x++)
            {
                if ((ReadPixel(frame, x, y) & 0xFF) < 0x80)
                {
                    dark++;
                }
            }
        }

        return dark;
    }

    /// <summary>Draws like the note editor: a line's clip pushed and popped, then the line's text.</summary>
    private sealed class ClipThenText : Control
    {
        public override void Render(DrawingContext context)
        {
            using (context.PushClip(new Rect(0, 0, Bounds.Width, 30)))
            {
                context.FillRectangle(Brushes.White, new Rect(0, 0, 4, 4));
            }

            FormattedText text = new("Ship the beta", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Typeface.Default, 16, Brushes.Black);
            context.DrawText(text, new Point(10, 10));
        }
    }

    private static uint ReadPixel(CapturedFrame frame, int x, int y) =>
        BitConverter.ToUInt32(frame.ReadOnlySpan.Slice((y * frame.Stride) + (x * CapturedFrame.BYTES_PER_PIXEL), 4));

    private static int CountDifferentPixels(Core.Imaging.DecodedImage first, Core.Imaging.DecodedImage second)
    {
        var different = 0;
        for (var y = 0; y < first.Height; y += 2)
        {
            for (var x = 0; x < first.Width; x += 2)
            {
                var offset = (y * first.Stride) + (x * 4);
                if (Math.Abs(first.Bgra[offset] - second.Bgra[offset]) > 40)
                {
                    different++;
                }
            }
        }

        return different;
    }
}
