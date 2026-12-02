using SkiaSharp;

namespace NotPad.Core.Imaging;

/// <summary>The only file in the application that touches SkiaSharp directly.</summary>
/// <remarks>
/// <para>
/// <b>Raw surfaces are installed, not copied.</b> <c>SKBitmap.InstallPixels</c> points Skia at
/// the caller's buffer instead of duplicating it, which matters because that buffer is a pooled
/// 5-8 MB capture frame arriving eight times a second. The consequence is a hard rule: every
/// operation on such a bitmap must complete inside the <c>fixed</c> block that pins the memory,
/// because the moment the pin is released the bitmap points at whatever the GC did next.
/// </para>
/// <para>
/// <b>SkiaSharp is allowed in Core.</b> It is a plain imaging library with no UI thread, no
/// dispatcher and no framework lifecycle — unlike Avalonia's bitmap types, which is the whole
/// reason the encoding path does not use them.
/// </para>
/// </remarks>
internal sealed class SkiaImageCodec : IImageCodec
{
    private const int BGRA_BYTES_PER_PIXEL = 4;

    /// <summary>
    /// Mitchell cubic resampling. Bilinear is faster and produces visible aliasing on the
    /// downscales this app actually does — text and window edges shrunk by 2x or more, which is
    /// exactly the content that has to stay readable in a bug report.
    /// </summary>
    private static readonly SKSamplingOptions _downscaleSampling = new(SKCubicResampler.Mitchell);

    public byte[] EncodeJpeg(ReadOnlySpan<byte> bgra, int width, int height, int stride, int quality, int maxLongEdge)
    {
        // JPEG has no alpha channel, so declaring the source opaque avoids a pointless
        // premultiply pass on every frame.
        return Encode(bgra, width, height, stride, SKAlphaType.Opaque, maxLongEdge, SKEncodedImageFormat.Jpeg, quality);
    }

    public byte[] EncodePng(ReadOnlySpan<byte> bgra, int width, int height, int stride, int maxLongEdge)
    {
        // No quality parameter: PNG is lossless by decision, so that a screenshot of a rendering
        // bug does not acquire compression artefacts that look like the bug. The long-edge cap is
        // the caller's — screenshots pass 0, the recorder passes the size its header declares.
        return Encode(bgra, width, height, stride, SKAlphaType.Unpremul, maxLongEdge, SKEncodedImageFormat.Png, quality: 100);
    }

    public DecodedImage Decode(ReadOnlySpan<byte> encoded)
    {
        using var decoded = DecodeToBgra(encoded);
        return ToDecodedImage(decoded);
    }

    public byte[] MakeThumbnailPng(ReadOnlySpan<byte> encodedSource, int maxEdge)
    {
        using var decoded = DecodeToBgra(encodedSource);

        var target = FitInside(decoded.Width, decoded.Height, maxEdge);
        if (target.Width == decoded.Width && target.Height == decoded.Height)
        {
            return EncodeBitmap(decoded, SKEncodedImageFormat.Png, quality: 100);
        }

        using var resized = ResizeOrThrow(decoded, target);
        return EncodeBitmap(resized, SKEncodedImageFormat.Png, quality: 100);
    }

    public (int Width, int Height) GetEncodedSize(int width, int height, int maxLongEdge)
    {
        var fitted = FitInside(width, height, maxLongEdge);
        return (fitted.Width, fitted.Height);
    }

    /// <summary>Pins the caller's buffer, wraps it in an <c>SKBitmap</c>, optionally rescales, encodes.</summary>
    private static unsafe byte[] Encode(
        ReadOnlySpan<byte> bgra,
        int width,
        int height,
        int stride,
        SKAlphaType alphaType,
        int maxLongEdge,
        SKEncodedImageFormat format,
        int quality)
    {
        ValidateSurface(bgra, width, height, stride);

        SKImageInfo info = new(width, height, SKColorType.Bgra8888, alphaType);

        fixed (byte* pixels = bgra)
        {
            using SKBitmap source = new();

            if (!source.InstallPixels(info, (nint)pixels, stride))
            {
                throw new ImageDecodeException($"Skia refused a {width}x{height} BGRA surface with stride {stride}.");
            }

            var target = maxLongEdge > 0 ? FitInside(width, height, maxLongEdge) : new SKSizeI(width, height);
            if (target.Width == width && target.Height == height)
            {
                return EncodeBitmap(source, format, quality);
            }

            // Resize copies, so the result outlives the pin — but it is still created inside the
            // fixed block, because the source it reads from does not.
            using var resized = ResizeOrThrow(source, target);
            return EncodeBitmap(resized, format, quality);
        }
    }

    /// <summary>
    /// Decodes into BGRA32, refusing anything whose declared pixel count is a decompression bomb.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The size is read from the codec, before the decode.</b> <c>SKCodec.Create</c> parses
    /// only the header, so a PNG declaring 20000 x 20000 of all-zero image data — under a hundred
    /// kilobytes on disk, which every byte-size check in the application waves through — is
    /// rejected here instead of asking Skia for 1.6 GB and then another 1.6 GB for the BGRA copy.
    /// </para>
    /// <para>
    /// This is the choke point every decode in the application goes through: import, thumbnail,
    /// clipboard paste, and every <c>.nxrec</c> frame payload, which is a JPEG and subject to
    /// exactly the same attack.
    /// </para>
    /// </remarks>
    private static SKBitmap DecodeToBgra(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length == 0)
        {
            throw new ImageDecodeException("Cannot decode an empty buffer as an image.");
        }

        EnsureWithinPixelCeiling(encoded);

        SKBitmap? decoded;

        try
        {
            decoded = SKBitmap.Decode(encoded);
        }
        catch (ArgumentNullException ex)
        {
            // SkiaSharp does not return null for bytes it cannot identify: it builds a codec,
            // gets null, and throws ArgumentNullException naming its own internal parameter. That
            // is the ordinary "this file is not an image" path, and it was escaping as an
            // exception type no caller filters on — through ThumbnailService's unawaited Task.Run,
            // and past the per-file catch that is supposed to let a multi-select import continue.
            throw new ImageDecodeException($"Skia could not decode {encoded.Length} bytes as an image.", ex);
        }

        if (decoded == null)
        {
            throw new ImageDecodeException($"Skia could not decode {encoded.Length} bytes as an image.");
        }

        if (decoded.ColorType == SKColorType.Bgra8888)
        {
            return decoded;
        }

        // Skia picks whatever colour type suits the source format. Everything downstream — the
        // WriteableBitmap copy in particular — assumes BGRA32, so the conversion happens here
        // once rather than being handled at each consumer.
        try
        {
            return decoded.Copy(SKColorType.Bgra8888)
                ?? throw new ImageDecodeException($"Skia could not convert a {decoded.ColorType} image to BGRA32.");
        }
        finally
        {
            decoded.Dispose();
        }
    }

    /// <summary>
    /// Reads the header only and refuses a surface larger than
    /// <see cref="AppConstants.MAX_IMAGE_PIXELS"/>.
    /// </summary>
    /// <remarks>
    /// A codec that will not open at all is left to <c>SKBitmap.Decode</c> to report, so that the
    /// message the user sees still names the real problem rather than this check.
    /// </remarks>
    private static unsafe void EnsureWithinPixelCeiling(ReadOnlySpan<byte> encoded)
    {
        int width;
        int height;

        fixed (byte* bytes = encoded)
        {
            // SKData over the caller's memory rather than a copy of it. Copying would allocate a
            // second 256 MB buffer inside the check whose whole purpose is to avoid a large
            // allocation, which would be an odd way to fix a decompression bomb.
            using var data = SKData.Create((nint)bytes, encoded.Length);

            SKCodec? codec = null;

            try
            {
                codec = SKCodec.Create(data);

                if (codec == null)
                {
                    return;
                }

                width = codec.Info.Width;
                height = codec.Info.Height;
            }
            catch (ArgumentNullException)
            {
                // Not a format Skia recognises from its header. SkiaSharp reports that by
                // throwing rather than by returning null, which is worth catching precisely
                // because it is surprising: letting it out would replace the decoder's own clear
                // "these bytes are not an image" with a null-argument error naming an internal
                // parameter. SKBitmap.Decode is left to give the real message.
                return;
            }
            finally
            {
                codec?.Dispose();
            }
        }

        if ((long)width * height > AppConstants.MAX_IMAGE_PIXELS)
        {
            throw new ImageDecodeException(
                $"That image is {width}x{height}, which is larger than {AppConstants.APP_NAME} will decode.");
        }
    }

    private static DecodedImage ToDecodedImage(SKBitmap bitmap)
    {
        var stride = bitmap.RowBytes;
        var pixels = bitmap.GetPixelSpan();

        // Checked and widened: a decoded surface above 2 GB overflows an int multiply, and a
        // wrapped positive length produces a DecodedImage claiming more bytes than it holds.
        // MAX_IMAGE_PIXELS makes this unreachable; it is still the arithmetic that says so.
        var length = checked((long)stride * bitmap.Height);

        if (length > Array.MaxLength)
        {
            throw new ImageDecodeException(
                $"A {bitmap.Width}x{bitmap.Height} decoded surface needs {length} bytes, which is more than one array can hold.");
        }

        var buffer = DecodedImage.RentBuffer((int)length);

        try
        {
            pixels.Slice(0, (int)length).CopyTo(buffer);
            return new DecodedImage(bitmap.Width, bitmap.Height, stride, buffer, (int)length);
        }
        catch
        {
            // The DecodedImage never took ownership, so the rented buffer would otherwise be one
            // the pool has handed out and will never see again.
            DecodedImage.ReturnBuffer(buffer);
            throw;
        }
    }

    private static byte[] EncodeBitmap(SKBitmap bitmap, SKEncodedImageFormat format, int quality)
    {
        using var image = SKImage.FromBitmap(bitmap)
            ?? throw new ImageDecodeException($"Skia could not wrap a {bitmap.Width}x{bitmap.Height} bitmap for encoding.");

        using var data = image.Encode(format, quality)
            ?? throw new ImageDecodeException($"Skia could not encode a {bitmap.Width}x{bitmap.Height} bitmap as {format}.");

        return data.ToArray();
    }

    private static SKBitmap ResizeOrThrow(SKBitmap source, SKSizeI target)
    {
        SKImageInfo info = new(target.Width, target.Height, source.ColorType, source.AlphaType);

        return source.Resize(info, _downscaleSampling)
            ?? throw new ImageDecodeException(
                $"Skia could not resize a {source.Width}x{source.Height} bitmap to {target.Width}x{target.Height}.");
    }

    /// <summary>Largest size with the source aspect ratio whose long edge is at most <paramref name="maxEdge"/>.</summary>
    private static SKSizeI FitInside(int width, int height, int maxEdge)
    {
        var longEdge = Math.Max(width, height);
        if (maxEdge <= 0 || longEdge <= maxEdge)
        {
            return new SKSizeI(width, height);
        }

        var scale = (double)maxEdge / longEdge;

        // A dimension can round to zero on an extreme aspect ratio, and a zero-sized bitmap is a
        // Skia failure rather than a small image, so both are floored at one pixel.
        return new SKSizeI(
            Math.Max(1, (int)Math.Round(width * scale)),
            Math.Max(1, (int)Math.Round(height * scale)));
    }

    private static void ValidateSurface(ReadOnlySpan<byte> bgra, int width, int height, int stride)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException($"Surface dimensions must be positive but were {width}x{height}.", nameof(width));
        }

        // Widened before the comparison: width * 4 overflows an int above 536 million pixels of
        // width, and a wrapped negative product makes this check pass for a surface it should refuse.
        if (stride < (long)width * BGRA_BYTES_PER_PIXEL)
        {
            throw new ArgumentException($"Stride {stride} is too small for a {width}-pixel-wide BGRA32 row.", nameof(stride));
        }

        if (bgra.Length < (long)stride * height)
        {
            throw new ArgumentException(
                $"Buffer holds {bgra.Length} bytes but a {width}x{height} surface with stride {stride} needs {(long)stride * height}.",
                nameof(bgra));
        }
    }
}
