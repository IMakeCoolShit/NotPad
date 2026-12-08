using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using NotPad.Core.Capture;

namespace NotPad.Services;

/// <summary>A capture backend that only ever sees NotPad's own windows: the "NotPad window only" recording.</summary>
/// <remarks>
/// <para>
/// Every frame is drawn from the visual tree of the window <c>pickWindow</c> names at that moment (the shell, the
/// editor, the viewer), so a recording can follow the user from the note into the editor and back without ever
/// reading the screen. Other applications, notifications and the desktop cannot appear in it.
/// </para>
/// <para>
/// Construct on the UI thread: the frame size is read from the window there, once, because the recording's header
/// declares it before the first frame.
/// </para>
/// </remarks>
internal sealed class AppWindowCaptureFactory : IScreenCaptureFactory
{
    /// <summary>
    /// The fewest lines a recording has: a smaller window is recorded at Full HD, drawn at that size rather than
    /// stretched, so its words stay sharp in the video.
    /// </summary>
    internal const int MIN_FRAME_HEIGHT = 1080;

    /// <summary>The most a small window is enlarged, so a tiny one does not make a huge recording.</summary>
    internal const double MAX_UPSCALE = 3;

    /// <summary>How long a capture tick waits for the UI thread to draw before calling the frame lost.</summary>
    internal static readonly TimeSpan RenderTimeout = TimeSpan.FromSeconds(5);

    private readonly Func<TopLevel?> _pickWindow;

    public AppWindowCaptureFactory(Func<TopLevel?> pickWindow, TopLevel sizeFrom)
    {
        Dispatcher.UIThread.VerifyAccess();
        _pickWindow = pickWindow;

        FrameSize = FrameSizeFor(PixelSize.FromSize(sizeFrom.ClientSize, sizeFrom.RenderScaling));
    }

    /// <summary>The size of every frame of the recording, in pixels.</summary>
    public PixelSize FrameSize { get; }

    public IScreenCapture Create(CaptureIntent intent = CaptureIntent.Screenshot) => new AppWindowCapture(this);

    /// <summary>
    /// The frame for a window of <paramref name="window"/> pixels: its own shape, at least
    /// <see cref="MIN_FRAME_HEIGHT"/> tall (enlarged at most <see cref="MAX_UPSCALE"/> times), with even sides.
    /// </summary>
    internal static PixelSize FrameSizeFor(PixelSize window)
    {
        var upscale = window.Height > 0 ? Math.Clamp((double)MIN_FRAME_HEIGHT / window.Height, 1, MAX_UPSCALE) : 1;
        var width = (int)Math.Round(window.Width * upscale);
        var height = (int)Math.Round(window.Height * upscale);

        // Even sides: the MP4 export is 4:2:0, which needs them, and a one-pixel crop is invisible.
        return new PixelSize(Math.Max(2, width & ~1), Math.Max(2, height & ~1));
    }

    /// <summary>One capture session's view of the factory; the capture thread owns it.</summary>
    private sealed class AppWindowCapture(AppWindowCaptureFactory owner) : IScreenCapture
    {
        /// <summary>Created, used and disposed on the UI thread only.</summary>
        private AppWindowFrameRenderer? _renderer;

        public bool IsSupported => true;

        public string? UnsupportedReason => null;

        public bool IsLikelyXWayland => false;

        public IReadOnlyList<CaptureDisplay> GetDisplays() => [];

        public CaptureRegion GetVirtualScreenBounds() => new(0, 0, owner.FrameSize.Width, owner.FrameSize.Height);

        public CapturedFrame Capture(CaptureRegion region)
        {
            var frame = RenderFrame();
            if (region == GetVirtualScreenBounds())
            {
                return frame;
            }

            using (frame)
            {
                return Crop(frame, region.Intersect(GetVirtualScreenBounds()));
            }
        }

        public void Dispose()
        {
            // The renderer's bitmaps belong to the UI thread; the capture thread only asks for them to go.
            Dispatcher.UIThread.Post(() =>
            {
                _renderer?.Dispose();
                _renderer = null;
            });
        }

        private static CapturedFrame Crop(CapturedFrame source, CaptureRegion region)
        {
            if (region.IsEmpty)
            {
                throw new ScreenCaptureException("The recorded area is outside NotPad's window.");
            }

            var rowBytes = region.Width * CapturedFrame.BYTES_PER_PIXEL;
            CapturedFrame cropped = new(region.Width, region.Height, rowBytes);
            for (var row = 0; row < region.Height; row++)
            {
                source.ReadOnlySpan.Slice(((region.Y + row) * source.Stride) + (region.X * CapturedFrame.BYTES_PER_PIXEL), rowBytes)
                    .CopyTo(cropped.Span.Slice(row * rowBytes, rowBytes));
            }

            return cropped;
        }

        /// <summary>Draws one frame on the UI thread; the capture thread blocks here until it is done.</summary>
        private CapturedFrame RenderFrame()
        {
            var size = owner.FrameSize;
            CapturedFrame frame = new(size.Width, size.Height, size.Width * CapturedFrame.BYTES_PER_PIXEL);

            try
            {
                if (Dispatcher.UIThread.CheckAccess())
                {
                    Render(frame);
                    return frame;
                }

                var operation = Dispatcher.UIThread.InvokeAsync(() => Render(frame), DispatcherPriority.Normal);
                if (!operation.GetTask().Wait(RenderTimeout) && operation.Abort())
                {
                    throw new ScreenCaptureException("NotPad's window did not draw in time.");
                }

                // Finished in time, or already drawing when the wait gave up: either way it completes before the frame moves on.
                operation.GetTask().GetAwaiter().GetResult();
                return frame;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

        private void Render(CapturedFrame frame)
        {
            _renderer ??= new AppWindowFrameRenderer(owner._pickWindow, owner.FrameSize);
            _renderer.RenderInto(frame);
        }
    }
}
