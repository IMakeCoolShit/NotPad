using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using NotPad.Core.Imaging;

namespace NotPad.Services;

/// <summary>Turns framework-free decoded pixels into an Avalonia bitmap. UI thread only.</summary>
/// <remarks>
/// <para>
/// <b>This is the whole boundary between the decode pipeline and the UI.</b> Everything below it
/// works on <see cref="DecodedImage"/>, which is a plain array and can be produced on a worker
/// thread; everything above it works on <c>Bitmap</c>, which cannot. Keeping the conversion in
/// one place means there is exactly one line in the codebase that has to be on the UI thread for
/// a frame to appear, and it is this one.
/// </para>
/// <para>
/// <b>The row copy honours both strides.</b> Skia's decoded stride and Avalonia's framebuffer
/// <c>RowBytes</c> are independently chosen and are not reliably equal — a single
/// <c>Marshal.Copy</c> of the whole buffer produces a picture that shears progressively down the
/// frame, which looks like a decoder bug and is not one.
/// </para>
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
