using System.Buffers;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;
using Avalonia.Platform;
using NotPad.Core.Capture;

namespace NotPad.Services;

/// <summary>Draws one NotPad window into a fixed-size BGRA frame. UI thread only.</summary>
/// <remarks>
/// <para>
/// The window is rendered from its own visual tree, never read back from the screen, so nothing another
/// application draws can end up in the frame, and it works the same headless, on Wayland and on Windows.
/// </para>
/// <para>
/// The frame size is fixed for the whole recording, because the <c>.nxrec</c> header declares it before the
/// first frame. A window of another size (the editor, or the shell after a resize) is scaled to fit and
/// centred on <see cref="BACKGROUND_COLOR"/> rather than cropped.
/// </para>
/// </remarks>
internal sealed class AppWindowFrameRenderer(Func<TopLevel?> pickWindow, PixelSize frameSize) : IDisposable
{
    /// <summary>The colour around a window that does not fill the frame: NotPad's dark chrome.</summary>
    internal const uint BACKGROUND_COLOR = 0xFF1E1F22;

    private static readonly Vector _dpi = new(96, 96);
    private static readonly IImmutableSolidColorBrush _background = new ImmutableSolidColorBrush(Color.FromUInt32(BACKGROUND_COLOR));

    private RenderTargetBitmap? _frameTarget;
    private RenderTargetBitmap? _windowTarget;
    private PixelSize _windowTargetSize;
    private double _windowTargetScaling;
    private bool _disposed;

    public PixelSize FrameSize => frameSize;

    /// <summary>Draws the picked window and copies the pixels into <paramref name="frame"/>, which must be <see cref="FrameSize"/>.</summary>
    public void RenderInto(CapturedFrame frame)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (frame.Width != frameSize.Width || frame.Height != frameSize.Height)
        {
            throw new ArgumentException("The frame is not the size this renderer draws.", nameof(frame));
        }

        _frameTarget ??= new RenderTargetBitmap(frameSize, _dpi);

        var window = pickWindow();
        using (var context = _frameTarget.CreateDrawingContext())
        {
            Rect full = new(0, 0, frameSize.Width, frameSize.Height);
            context.FillRectangle(_background, full);

            var windowImage = window == null ? null : RenderWindow(window);
            if (windowImage != null)
            {
                Rect source = new(0, 0, windowImage.PixelSize.Width, windowImage.PixelSize.Height);
                context.DrawImage(windowImage, source, Fit(source.Size, full.Size));
            }
        }

        using var pinned = frame.Buffer.AsMemory().Pin();
        using FrameBuffer target = new(pinned, frameSize, frame.Stride);
        _frameTarget.CopyPixels(target);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _frameTarget?.Dispose();
        _windowTarget?.Dispose();
    }

    /// <summary>How much larger than its own <paramref name="window"/> pixels a window is drawn to fill <paramref name="frame"/>: 1 or more.</summary>
    internal static double UpscaleFor(PixelSize window, PixelSize frame) =>
        window.Width <= 0 || window.Height <= 0
            ? 1
            : Math.Max(1, Math.Min((double)frame.Width / window.Width, (double)frame.Height / window.Height));

    /// <summary>The largest rectangle of <paramref name="content"/>'s shape that fits <paramref name="area"/>, centred.</summary>
    internal static Rect Fit(Size content, Size area)
    {
        if (content.Width <= 0 || content.Height <= 0)
        {
            return default;
        }

        var scale = Math.Min(area.Width / content.Width, area.Height / content.Height);
        var width = content.Width * scale;
        var height = content.Height * scale;
        return new Rect((area.Width - width) / 2, (area.Height - height) / 2, width, height);
    }

    /// <summary>
    /// The window drawn at the size it fills the frame (never smaller than its own pixels), so a window smaller than
    /// the frame is drawn sharp rather than stretched; null when it has no size to draw.
    /// </summary>
    private RenderTargetBitmap? RenderWindow(TopLevel window)
    {
        var scaling = window.RenderScaling * UpscaleFor(PixelSize.FromSize(window.ClientSize, window.RenderScaling), frameSize);
        var pixels = PixelSize.FromSize(window.ClientSize, scaling);
        if (pixels.Width <= 0 || pixels.Height <= 0)
        {
            return null;
        }

        if (_windowTarget == null || pixels != _windowTargetSize || Math.Abs(scaling - _windowTargetScaling) > double.Epsilon)
        {
            _windowTarget?.Dispose();
            _windowTarget = new RenderTargetBitmap(pixels, _dpi * scaling);
            _windowTargetSize = pixels;
            _windowTargetScaling = scaling;
        }

        // Layout first: a recording ticks between the dispatcher's own passes, and a half-measured window
        // would show controls stacked at the origin for a frame.
        window.UpdateLayout();
        _windowTarget.Render(window);
        return _windowTarget;
    }

    /// <summary>The captured frame's pooled buffer, presented to Avalonia as a BGRA framebuffer to copy into.</summary>
    private sealed class FrameBuffer(MemoryHandle pinned, PixelSize size, int stride) : ILockedFramebuffer
    {
        public unsafe IntPtr Address => (IntPtr)pinned.Pointer;

        public PixelSize Size => size;

        public int RowBytes => stride;

        public Vector Dpi => _dpi;

        public PixelFormat Format => PixelFormat.Bgra8888;

        public AlphaFormat AlphaFormat => AlphaFormat.Premul;

        public void Dispose()
        {
            // The pin belongs to the caller, which releases it after the copy.
        }
    }
}
