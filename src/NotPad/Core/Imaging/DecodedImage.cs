using System.Buffers;

namespace NotPad.Core.Imaging;

/// <summary>A decoded surface in BGRA32, with no UI-framework types anywhere in it.</summary>
/// <remarks>
/// <para>
/// This exists so decoding can happen on a worker thread. The recording player decodes a frame
/// off the UI thread, gets one of these back, and only then touches Avalonia — to copy the
/// pixels into a <c>WriteableBitmap</c>, which must happen on the UI thread. Returning an
/// Avalonia bitmap from the decoder would force the whole decode onto the UI thread and stutter
/// playback.
/// </para>
/// <para>
/// <b>The buffer is pooled, and the owner must dispose it.</b> An earlier version allocated a
/// fresh array per frame and argued that decoded frames arrive "at most once per displayed frame
/// rather than at capture rate". At fifteen frames a second a 1920x1080 surface is 7.91 MiB per
/// frame, which is 119 MiB a second straight onto the large object heap — measured at eight
/// gen-2 collections per thirty frames, every one of them a pause on the thread the player's
/// 16 ms timer is trying to hit. The ownership rule the same comment worried about turns out to
/// be one <c>using</c>: the consumer copies the pixels into a bitmap and is done with this object
/// on the next line, and the player's frame cache never sees it at all.
/// </para>
/// <para>
/// <b><see cref="Bgra"/> is longer than the picture.</b> A pooled array is at least the size
/// asked for and usually more, so <see cref="PixelByteLength"/> is the number of bytes that hold
/// pixels and <c>Bgra.Length</c> is not. Every consumer walks rows by
/// <see cref="Stride"/> and <see cref="Height"/>, which is what it had to do anyway — Skia's
/// decoded stride and Avalonia's framebuffer row length are independently chosen.
/// </para>
/// </remarks>
internal sealed class DecodedImage(int width, int height, int stride, byte[] bgra, int pixelByteLength) : IDisposable
{
    private byte[]? _bgra = bgra;

    public int Width => width;

    public int Height => height;

    public int Stride => stride;

    /// <summary>Bytes of <see cref="Bgra"/> that hold pixel data: <c>Stride * Height</c>.</summary>
    public int PixelByteLength => pixelByteLength;

    /// <summary>
    /// The pooled buffer. Its length is at least <see cref="PixelByteLength"/> and often more.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The image has been disposed and the buffer returned.</exception>
    public byte[] Bgra
    {
        get
        {
            ObjectDisposedException.ThrowIf(_bgra == null, this);
            return _bgra;
        }
    }

    /// <summary>Rents a buffer for a decoder that is about to build one of these.</summary>
    /// <remarks>
    /// Renting is exposed rather than done in a constructor because the decoder has to copy into
    /// the buffer before it can hand ownership over, and a copy that throws must return it.
    /// </remarks>
    internal static byte[] RentBuffer(int minimumLength) => ArrayPool<byte>.Shared.Rent(minimumLength);

    /// <summary>Returns a buffer that never became a <see cref="DecodedImage"/>.</summary>
    internal static void ReturnBuffer(byte[] buffer) => ArrayPool<byte>.Shared.Return(buffer);

    /// <summary>Returns the buffer to the pool. Idempotent.</summary>
    public void Dispose()
    {
        var buffer = _bgra;
        if (buffer == null)
        {
            return;
        }

        _bgra = null;
        ArrayPool<byte>.Shared.Return(buffer);
    }
}
