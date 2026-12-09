using System.Buffers;
using SkiaSharp;

namespace NotPad.Core.Imaging;

/// <summary>Encodes and decodes images through SkiaSharp; the editor's picture painter is the only other Core file that touches it.</summary>
/// <remarks>
/// Raw surfaces are installed with <c>SKBitmap.InstallPixels</c>, not copied, because they are pooled
/// multi-megabyte capture frames. Every operation on such a bitmap must therefore finish inside the
/// <c>fixed</c> block that pins the memory. SkiaSharp is allowed in Core because it has no UI thread
/// or framework lifecycle.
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
        using var data = EncodeJpegData(bgra, width, height, stride, quality, maxLongEdge);
        return data.ToArray();
    }

    public void EncodeJpeg(ReadOnlySpan<byte> bgra, int width, int height, int stride, int quality, int maxLongEdge, IBufferWriter<byte> destination)
    {
        using var data = EncodeJpegData(bgra, width, height, stride, quality, maxLongEdge);
        CopyTo(data, destination);
    }

    public byte[] EncodePng(ReadOnlySpan<byte> bgra, int width, int height, int stride, int maxLongEdge)
    {
        using var data = EncodePngData(bgra, width, height, stride, maxLongEdge);
        return data.ToArray();
    }

    public void EncodePng(ReadOnlySpan<byte> bgra, int width, int height, int stride, int maxLongEdge, IBufferWriter<byte> destination)
    {
        using var data = EncodePngData(bgra, width, height, stride, maxLongEdge);
        CopyTo(data, destination);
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
            using var whole = EncodeBitmap(decoded, SKEncodedImageFormat.Png, quality: 100);
            return whole.ToArray();
        }

        using var resized = ResizeOrThrow(decoded, target);
        using var data = EncodeBitmap(resized, SKEncodedImageFormat.Png, quality: 100);
        return data.ToArray();
    }

    public (int Width, int Height) GetEncodedSize(int width, int height, int maxLongEdge)
    {
        var fitted = FitInside(width, height, maxLongEdge);
        return (fitted.Width, fitted.Height);
    }

    /// <summary>JPEG has no alpha channel, so the source is declared opaque: no pointless premultiply pass on every frame.</summary>
    private static SKData EncodeJpegData(ReadOnlySpan<byte> bgra, int width, int height, int stride, int quality, int maxLongEdge) =>
        Encode(bgra, width, height, stride, SKAlphaType.Opaque, maxLongEdge, SKEncodedImageFormat.Jpeg, quality);

    /// <summary>
    /// No quality parameter: PNG is lossless by decision, so that a screenshot of a rendering bug does not acquire
    /// compression artefacts that look like the bug. The long-edge cap is the caller's: screenshots pass 0, the
    /// recorder passes the size its header declares.
    /// </summary>
    private static SKData EncodePngData(ReadOnlySpan<byte> bgra, int width, int height, int stride, int maxLongEdge) =>
        Encode(bgra, width, height, stride, SKAlphaType.Unpremul, maxLongEdge, SKEncodedImageFormat.Png, quality: 100);

    /// <summary>Appends the encoded bytes, which are in Skia's native memory, to <paramref name="destination"/>.</summary>
    private static void CopyTo(SKData data, IBufferWriter<byte> destination)
    {
        var encoded = data.AsSpan();
        encoded.CopyTo(destination.GetSpan(encoded.Length));
        destination.Advance(encoded.Length);
    }

    /// <summary>Pins the caller's buffer, wraps it in an <c>SKBitmap</c>, optionally rescales, encodes.</summary>
    private static unsafe SKData Encode(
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
    /// The size is read from the codec header before decoding, so a tiny file declaring a huge image
    /// (a decompression bomb) is rejected before Skia allocates for it. Every decode in the application
    /// goes through here, including <c>.nxrec</c> frame payloads.
    /// </remarks>
    private static SKBitmap DecodeToBgra(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length == 0)
        {
            throw new ImageDecodeException("Cannot decode an empty buffer as an image.");
        }

        var origin = ReadOriginWithinPixelCeiling(encoded);

        SKBitmap? decoded;

        try
        {
            decoded = SKBitmap.Decode(encoded);
        }
        catch (ArgumentNullException ex)
        {
            // SkiaSharp throws ArgumentNullException (not null) for bytes it cannot identify. That
            // is the ordinary "not an image" path, so translate it to the type callers filter on.
            throw new ImageDecodeException($"Skia could not decode {encoded.Length} bytes as an image.", ex);
        }

        if (decoded == null)
        {
            throw new ImageDecodeException($"Skia could not decode {encoded.Length} bytes as an image.");
        }

        if (decoded.ColorType != SKColorType.Bgra8888)
        {
            // Skia picks whatever colour type suits the source format. Everything downstream — the
            // WriteableBitmap copy in particular — assumes BGRA32, so the conversion happens here
            // once rather than being handled at each consumer.
            using var original = decoded;
            decoded = original.Copy(SKColorType.Bgra8888)
                ?? throw new ImageDecodeException($"Skia could not convert a {original.ColorType} image to BGRA32.");
        }

        return ApplyOrigin(decoded, origin);
    }

    /// <summary>
    /// Turns a picture stored sideways or mirrored upright, as its EXIF orientation asks.
    /// Disposes <paramref name="source"/> when it returns a new bitmap.
    /// </summary>
    /// <remarks>
    /// <c>SKBitmap.Decode</c> ignores the orientation, so a portrait phone photo showed on its side,
    /// and saving marks onto it baked the wrong way up into the file.
    /// </remarks>
    private static SKBitmap ApplyOrigin(SKBitmap source, SKEncodedOrigin origin)
    {
        if (origin == SKEncodedOrigin.TopLeft)
        {
            return source;
        }

        using (source)
        {
            var width = source.Width;
            var height = source.Height;
            var swapsEdges = origin >= SKEncodedOrigin.LeftTop;

            SKImageInfo info = new(swapsEdges ? height : width, swapsEdges ? width : height, SKColorType.Bgra8888, source.AlphaType);
            SKBitmap upright = new(info);

            try
            {
                using SKCanvas canvas = new(upright);
                canvas.Clear(SKColors.Transparent);
                canvas.SetMatrix(GetOriginMatrix(origin, width, height));
                canvas.DrawBitmap(source, 0, 0);
                return upright;
            }
            catch
            {
                upright.Dispose();
                throw;
            }
        }
    }

    /// <summary>The transform from stored pixels to upright ones, as Skia's own <c>SkEncodedOriginToMatrix</c> builds it.</summary>
    private static SKMatrix GetOriginMatrix(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, width, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, width, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, height, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, height, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, height, -1, 0, width, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, width, 0, 0, 1),
        _ => SKMatrix.Identity
    };

    /// <summary>
    /// Reads the header only, refuses a surface larger than
    /// <see cref="AppConstants.MAX_IMAGE_PIXELS"/>, and returns the stored orientation.
    /// </summary>
    /// <remarks>
    /// A codec that will not open at all is left to <c>SKBitmap.Decode</c> to report, so that the
    /// message the user sees still names the real problem rather than this check.
    /// </remarks>
    private static unsafe SKEncodedOrigin ReadOriginWithinPixelCeiling(ReadOnlySpan<byte> encoded)
    {
        int width;
        int height;
        SKEncodedOrigin origin;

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
                    return SKEncodedOrigin.TopLeft;
                }

                width = codec.Info.Width;
                height = codec.Info.Height;
                origin = codec.EncodedOrigin;
            }
            catch (ArgumentNullException)
            {
                // Not a format Skia recognises; SkiaSharp throws instead of returning null.
                // SKBitmap.Decode is left to give the real message.
                return SKEncodedOrigin.TopLeft;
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

        return origin;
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

    /// <summary>Encodes the bitmap's own pixels into Skia's memory; the caller disposes the result.</summary>
    /// <remarks>
    /// Straight from the pixels rather than through <c>SKImage.FromBitmap</c>, which copies a bitmap whose pixels can
    /// still change, and a recording's are a pooled frame: a full-frame copy every frame for nothing. The bytes are the
    /// same, because <c>SKImage.Encode</c> encodes its pixels exactly this way.
    /// </remarks>
    private static SKData EncodeBitmap(SKBitmap bitmap, SKEncodedImageFormat format, int quality)
    {
        using var pixels = bitmap.PeekPixels()
            ?? throw new ImageDecodeException($"Skia could not read a {bitmap.Width}x{bitmap.Height} bitmap for encoding.");

        return pixels.Encode(format, quality)
            ?? throw new ImageDecodeException($"Skia could not encode a {bitmap.Width}x{bitmap.Height} bitmap as {format}.");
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
