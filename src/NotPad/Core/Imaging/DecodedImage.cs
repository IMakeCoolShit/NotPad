using System.Buffers;

namespace NotPad.Core.Imaging;

/// <summary>A decoded surface in BGRA32, with no UI-framework types anywhere in it.</summary>
/// <remarks>
/// <para>
/// Lets the recording player decode off the UI thread; only the copy into a <c>WriteableBitmap</c>
/// happens on the UI thread.
/// </para>
/// <para>
/// <b>The buffer is pooled, and the owner must dispose it</b>: a fresh 1080p array per frame would
/// put gen-2 GC pauses on the player's 16 ms timer. <see cref="Bgra"/> is usually longer than the
/// picture, so walk rows by <see cref="Stride"/> and <see cref="Height"/> and use
/// <see cref="PixelByteLength"/>, not <c>Bgra.Length</c>.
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
