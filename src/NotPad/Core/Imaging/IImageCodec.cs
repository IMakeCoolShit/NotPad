namespace NotPad.Core.Imaging;

/// <summary>Encodes, decodes and rescales images. The only seam over the imaging library.</summary>
/// <remarks>
/// <para>
/// <b>Avalonia can encode images and is deliberately not used for it.</b>
/// <c>Avalonia.Media.Imaging.Bitmap</c> would work, but it is a UI-framework type: using it here
/// would drag Avalonia into <c>Core</c>, which is the one thing the layering rule forbids, and
/// would tie the encoder thread to framework initialisation. Encoding happens on background
/// threads at capture rate and must not care whether a UI exists.
/// </para>
/// <para>
/// Every method is synchronous and CPU bound. Callers run them on a worker thread; wrapping them
/// in <c>Task</c> here would add an allocation and a state machine to something that never waits
/// on I/O.
/// </para>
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
    /// <para>
    /// Screenshots pass 0: a screenshot of a rendering bug must not be resampled, or the
    /// resampling becomes part of the evidence.
    /// </para>
    /// <para>
    /// <b>The recorder must pass its own cap.</b> The <c>.nxrec</c> header is written from
    /// <see cref="GetEncodedSize"/>, i.e. the post-downscale size, before the first frame exists.
    /// A PNG-codec recording whose frames were not downscaled therefore declared 1920x1080 while
    /// every frame was 3840x2160, and the reader, the player, the dimensions readout and the
    /// attachment row were all wrong by a factor of two.
    /// </para>
    /// </remarks>
    public byte[] EncodePng(ReadOnlySpan<byte> bgra, int width, int height, int stride, int maxLongEdge);

    /// <summary>Decodes an encoded image into BGRA32.</summary>
    /// <exception cref="ImageDecodeException">The bytes are not a decodable image.</exception>
    public DecodedImage Decode(ReadOnlySpan<byte> encoded);

    /// <summary>Decodes, fits inside a square of <paramref name="maxEdge"/>, and re-encodes as PNG.</summary>
    /// <exception cref="ImageDecodeException">The bytes are not a decodable image.</exception>
    public byte[] MakeThumbnailPng(ReadOnlySpan<byte> encodedSource, int maxEdge);

    /// <summary>The dimensions <see cref="EncodeJpeg"/> would produce for this source and cap.</summary>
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
