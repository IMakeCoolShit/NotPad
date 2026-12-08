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
/// <para>
/// The window is drawn through a <see cref="VisualBrush"/> under a scale, straight into the frame, so a window smaller
/// than the frame stays sharp. It is never rendered into a bitmap of a higher DPI: there, text a control draws after
/// it pops a clip (every line of the note editor) comes out scaled twice and lands off its line, so the frame would
/// show the editor empty.
/// </para>
/// </remarks>
internal sealed class AppWindowFrameRenderer(Func<TopLevel?> pickWindow, PixelSize frameSize) : IDisposable
{
    /// <summary>The colour around a window that does not fill the frame: NotPad's dark chrome.</summary>
    internal const uint BACKGROUND_COLOR = 0xFF1E1F22;

    private static readonly Vector _dpi = new(96, 96);
    private static readonly IImmutableSolidColorBrush _background = new ImmutableSolidColorBrush(Color.FromUInt32(BACKGROUND_COLOR));

    private RenderTargetBitmap? _frameTarget;
    private VisualBrush? _windowBrush;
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

            if (window != null)
            {
                DrawWindow(context, window, full.Size);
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
    }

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

    /// <summary>Draws <paramref name="window"/> scaled to fit <paramref name="area"/> and centred, as shapes and text rather than stretched pixels.</summary>
    private void DrawWindow(DrawingContext context, TopLevel window, Size area)
    {
        // Layout first: a recording ticks between the dispatcher's own passes, and a half-measured window
        // would show controls stacked at the origin for a frame.
        window.UpdateLayout();
        var size = window.ClientSize;
        var fitted = Fit(size, area);
        if (fitted.Width <= 0 || fitted.Height <= 0)
        {
            return;
        }

        if (_windowBrush?.Visual != window)
        {
            _windowBrush = new VisualBrush(window) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top };
        }

        var scale = fitted.Width / size.Width;
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(fitted.X, fitted.Y)))
        {
            context.DrawRectangle(_windowBrush, null, new Rect(size));
        }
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
