using System.Buffers;

namespace NotPad.Core.Imaging;

/// <summary>Encodes, decodes and rescales images. The only seam over the imaging library.</summary>
/// <remarks>
/// Avalonia's bitmap types are deliberately not used: they would pull the UI framework into
/// <c>Core</c> and tie background encoding to framework initialisation. Every method is synchronous
/// and CPU bound; callers run them on a worker thread.
/// </remarks>
internal interface IImageCodec
{
    /// <summary>
    /// Encodes a raw BGRA32 top-down surface as JPEG, downscaling first when its long edge
    /// exceeds <paramref name="maxLongEdge"/>.
    /// </summary>
    /// <remarks>
    /// The downscale happens before the encode, not after, which is what makes the size cap
    /// actually cheaper rather than just smaller: a 4K frame reduced to a 1920 long edge is a
    /// quarter of the pixels for the encoder to work through.
    /// </remarks>
    public byte[] EncodeJpeg(ReadOnlySpan<byte> bgra, int width, int height, int stride, int quality, int maxLongEdge);

    /// <summary>
    /// Encodes a raw BGRA32 top-down surface as lossless PNG, downscaling first when its long
    /// edge exceeds <paramref name="maxLongEdge"/>. Pass 0 for no cap.
    /// </summary>
    /// <remarks>
    /// Screenshots pass 0 so a rendering bug is not resampled away. The recorder must pass its own cap:
    /// the <c>.nxrec</c> header is written from <see cref="GetEncodedSize"/> before the first frame, so
    /// frames encoded at another size would contradict it.
    /// </remarks>
    public byte[] EncodePng(ReadOnlySpan<byte> bgra, int width, int height, int stride, int maxLongEdge);

    /// <summary>As <see cref="EncodeJpeg(ReadOnlySpan{byte}, int, int, int, int, int)"/>, appending the bytes to <paramref name="destination"/>.</summary>
    /// <remarks>
    /// The recorder's form: it reuses one buffer for every frame, where a new array per frame (often past the
    /// large-object threshold) would leave garbage for the collector's slowest pass all through a recording.
    /// </remarks>
    public void EncodeJpeg(ReadOnlySpan<byte> bgra, int width, int height, int stride, int quality, int maxLongEdge, IBufferWriter<byte> destination) =>
        destination.Write(EncodeJpeg(bgra, width, height, stride, quality, maxLongEdge));

    /// <summary>As <see cref="EncodePng(ReadOnlySpan{byte}, int, int, int, int)"/>, appending the bytes to <paramref name="destination"/>.</summary>
    public void EncodePng(ReadOnlySpan<byte> bgra, int width, int height, int stride, int maxLongEdge, IBufferWriter<byte> destination) =>
        destination.Write(EncodePng(bgra, width, height, stride, maxLongEdge));

    /// <summary>Decodes an encoded image into BGRA32.</summary>
    /// <exception cref="ImageDecodeException">The bytes are not a decodable image.</exception>
    public DecodedImage Decode(ReadOnlySpan<byte> encoded);

    /// <summary>Decodes, fits inside a square of <paramref name="maxEdge"/>, and re-encodes as PNG.</summary>
    /// <exception cref="ImageDecodeException">The bytes are not a decodable image.</exception>
    public byte[] MakeThumbnailPng(ReadOnlySpan<byte> encodedSource, int maxEdge);

    /// <summary>The dimensions <see cref="EncodeJpeg(ReadOnlySpan{byte}, int, int, int, int, int)"/> would produce for this source and cap.</summary>
    /// <remarks>
    /// The recorder needs this before it encodes anything, because the <c>.nxrec</c> header
    /// declares the frame size and is written and flushed before the first frame exists. Asking
    /// the codec rather than repeating the aspect-ratio arithmetic is what keeps the declared
    /// size and the actual frames from drifting apart.
    /// </remarks>
    public (int Width, int Height) GetEncodedSize(int width, int height, int maxLongEdge);
}

/// <summary>Raised when bytes that were supposed to be an image are not one.</summary>
/// <remarks>
/// A decode failure is a normal, expected outcome here: the input may be a corrupt frame inside
/// an otherwise good recording, or a file the user renamed to <c>.png</c>. It is an exception
/// rather than a null return because every caller has to handle it, and a null that is ignored
/// turns into a null-reference crash three frames later.
/// </remarks>
internal sealed class ImageDecodeException(string message, Exception? innerException = null)
    : Exception(message, innerException);
