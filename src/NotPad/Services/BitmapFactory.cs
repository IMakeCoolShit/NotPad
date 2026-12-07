using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NotPad.Core.Imaging;

namespace NotPad.Services;

/// <summary>Turns framework-free decoded pixels into an Avalonia bitmap. UI thread only.</summary>
/// <remarks>
/// The single boundary between the worker-thread decode pipeline (<see cref="DecodedImage"/>) and Avalonia's
/// UI-thread <c>Bitmap</c>. Rows are copied one by one because Skia's stride and Avalonia's
/// <c>RowBytes</c> can differ, and a single bulk copy shears the picture.
/// </remarks>
internal static class BitmapFactory
{
    /// <summary>Standard 96 DPI. Frames are pixel data, not print output, so no scaling is implied.</summary>
    private static readonly Vector _defaultDpi = new(96, 96);

    /// <summary>Copies decoded BGRA pixels into a new writeable bitmap. Call on the UI thread.</summary>
    public static WriteableBitmap FromDecodedImage(DecodedImage image)
    {
        WriteableBitmap bitmap = new(
            new PixelSize(image.Width, image.Height),
            _defaultDpi,
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);

        try
        {
            using var framebuffer = bitmap.Lock();
            CopyRows(image, framebuffer);
        }
        catch
        {
            // The bitmap is not owned by anyone yet, so a failure here would leak its native
            // surface for the lifetime of the process rather than being collected.
            bitmap.Dispose();
            throw;
        }

        return bitmap;
    }

    /// <summary>An empty opaque bitmap for streamed video frames, filled with <see cref="CopyFrame"/>. Call on the UI thread.</summary>
    public static WriteableBitmap CreateVideoFrame(int width, int height) =>
        new(new PixelSize(width, height), _defaultDpi, PixelFormat.Bgra8888, AlphaFormat.Opaque);

    /// <summary>Copies one tightly packed BGRA frame of the bitmap's size into it. Call on the UI thread.</summary>
    public static void CopyFrame(byte[] bgra, WriteableBitmap bitmap)
    {
        using var framebuffer = bitmap.Lock();
        var stride = framebuffer.Size.Width * 4;
        var rowBytes = Math.Min(stride, framebuffer.RowBytes);
        var rows = Math.Min(framebuffer.Size.Height, bgra.Length / stride);
        for (var y = 0; y < rows; y++)
        {
            Marshal.Copy(bgra, y * stride, framebuffer.Address + (y * framebuffer.RowBytes), rowBytes);
        }
    }

    private static void CopyRows(DecodedImage image, ILockedFramebuffer framebuffer)
    {
        var rowBytes = Math.Min(image.Stride, framebuffer.RowBytes);
        var rows = Math.Min(image.Height, framebuffer.Size.Height);

        for (var y = 0; y < rows; y++)
        {
            var destination = framebuffer.Address + (y * framebuffer.RowBytes);
            Marshal.Copy(image.Bgra, y * image.Stride, destination, rowBytes);
        }
    }
}
