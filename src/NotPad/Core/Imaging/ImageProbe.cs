using System.Buffers.Binary;

namespace NotPad.Core.Imaging;

/// <summary>The image formats the importer recognises.</summary>
internal enum ProbedImageFormat
{
    /// <summary>The magic bytes match nothing known. The file is not imported.</summary>
    Unknown = 0,

    Png = 1,
    Jpeg = 2,
    Gif = 3,
    Bmp = 4,
    Webp = 5
}

/// <summary>What a probe found: the real format, and the dimensions from its header.</summary>
/// <remarks>
/// <para>
/// Dimensions are 0 when the format was recognised but the header could not be read far enough
/// to find them — a truncated file, or a JPEG whose frame header sits past the bytes supplied.
/// That is a distinct outcome from an unrecognised format and the importer treats it as such:
/// the file is still an image, it just gets stored without cached dimensions.
/// </para>
/// <para>
/// <b>The numbers are a claim the file makes about itself, not a measurement.</b> A 24-byte PNG
/// header can declare two billion by two billion, and those numbers used to be written straight
/// into the attachment row and shown on the tile.
/// <see cref="ExceedsPixelCeiling"/> is how a caller asks whether the claim is credible.
/// </para>
/// </remarks>
internal readonly record struct ImageProbeResult(ProbedImageFormat Format, int Width, int Height)
{
    public bool IsRecognised => Format != ProbedImageFormat.Unknown;

    public bool HasDimensions => Width > 0 && Height > 0 && !ExceedsPixelCeiling;

    /// <summary>True when the declared pixel count is beyond what the application will decode.</summary>
    public bool ExceedsPixelCeiling => (long)Width * Height > AppConstants.MAX_IMAGE_PIXELS;

    public static readonly ImageProbeResult Unrecognised = new(ProbedImageFormat.Unknown, 0, 0);
}

/// <summary>Identifies an image by its magic bytes and reads its dimensions without decoding it.</summary>
/// <remarks>
/// <para>
/// <b>The extension is never trusted.</b> An import is checked here before a single byte is
/// copied into the data folder, so a <c>.exe</c> renamed to <c>.png</c> is rejected at the door
/// rather than stored, listed, thumbnailed and eventually handed to the OS shell. That is the
/// whole reason this file exists; reading the dimensions is a convenience that comes free once
/// the header is already being parsed.
/// </para>
/// <para>
/// <b>It reads headers, it does not decode.</b> Probing a 200 MB image touches the first few
/// dozen bytes. Deciding whether to accept a file must not cost as much as accepting it, and a
/// full decode of hostile input is exactly what should not happen before the size check.
/// </para>
/// </remarks>
internal static class ImageProbe
{
    private const int JPEG_MIN_SEGMENT_LENGTH = 2;
    private const int WEBP_HEADER_LENGTH = 30;

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    private static ReadOnlySpan<byte> GifSignature => "GIF8"u8;

    private static ReadOnlySpan<byte> BmpSignature => "BM"u8;

    private static ReadOnlySpan<byte> RiffSignature => "RIFF"u8;

    private static ReadOnlySpan<byte> WebpSignature => "WEBP"u8;

    /// <summary>Identifies <paramref name="content"/> and reads its dimensions where it can.</summary>
    internal static ImageProbeResult Probe(ReadOnlySpan<byte> content)
    {
        if (content.StartsWith(PngSignature))
        {
            return ProbePng(content);
        }

        if (content.Length >= 3 && content[0] == 0xFF && content[1] == 0xD8 && content[2] == 0xFF)
        {
            return ProbeJpeg(content);
        }

        if (content.StartsWith(GifSignature))
        {
            return ProbeGif(content);
        }

        if (content.StartsWith(BmpSignature))
        {
            return ProbeBmp(content);
        }

        if (content.Length >= 12 && content.StartsWith(RiffSignature) && content.Slice(8, 4).SequenceEqual(WebpSignature))
        {
            return ProbeWebp(content);
        }

        return ImageProbeResult.Unrecognised;
    }

    /// <summary>The canonical extension for a probed format, including the leading dot.</summary>
    internal static string GetExtension(ProbedImageFormat format) => format switch
    {
        ProbedImageFormat.Png => ".png",
        ProbedImageFormat.Jpeg => ".jpg",
        ProbedImageFormat.Gif => ".gif",
        ProbedImageFormat.Bmp => ".bmp",
        ProbedImageFormat.Webp => ".webp",
        _ => throw new ArgumentException($"There is no extension for an unrecognised image format: {format}", nameof(format))
    };

    internal static string GetContentType(ProbedImageFormat format) => format switch
    {
        ProbedImageFormat.Png => "image/png",
        ProbedImageFormat.Jpeg => "image/jpeg",
        ProbedImageFormat.Gif => "image/gif",
        ProbedImageFormat.Bmp => "image/bmp",
        ProbedImageFormat.Webp => "image/webp",
        _ => throw new ArgumentException($"There is no content type for an unrecognised image format: {format}", nameof(format))
    };

    /// <summary>
    /// True when the file's real format matches the extension it claims. <c>.jpg</c> and
    /// <c>.jpeg</c> both name JPEG, which is the only alias that exists here.
    /// </summary>
    internal static bool MatchesExtension(ProbedImageFormat format, string extension)
    {
        if (format == ProbedImageFormat.Unknown)
        {
            return false;
        }

        var canonical = GetExtension(format);
        if (string.Equals(canonical, extension, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return format == ProbedImageFormat.Jpeg
            && string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>IHDR is always the first chunk, so width and height sit at fixed offsets 16 and 20.</summary>
    private static ImageProbeResult ProbePng(ReadOnlySpan<byte> content)
    {
        if (content.Length < 24)
        {
            return new ImageProbeResult(ProbedImageFormat.Png, 0, 0);
        }

        var width = BinaryPrimitives.ReadInt32BigEndian(content.Slice(16, 4));
        var height = BinaryPrimitives.ReadInt32BigEndian(content.Slice(20, 4));

        return new ImageProbeResult(ProbedImageFormat.Png, Sanitise(width), Sanitise(height));
    }

    /// <summary>
    /// JPEG has no fixed header: the dimensions live in a start-of-frame marker somewhere after a
    /// variable number of other segments, so the segment chain has to be walked.
    /// </summary>
    private static ImageProbeResult ProbeJpeg(ReadOnlySpan<byte> content)
    {
        var offset = 2;

        while (offset + 4 <= content.Length)
        {
            if (content[offset] != 0xFF)
            {
                // Out of sync with the segment chain. The file is a JPEG by its signature but its
                // structure is not readable, so it is reported without dimensions rather than
                // being scanned byte by byte for something that looks like a marker.
                break;
            }

            var marker = content[offset + 1];
            offset += 2;

            // Standalone markers carry no length field.
            if (marker is 0xD8 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }

            if (marker == 0xD9 || marker == 0xDA)
            {
                // End of image, or the start of entropy-coded scan data, past which there is no
                // frame header left to find.
                break;
            }

            if (offset + 2 > content.Length)
            {
                break;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(content.Slice(offset, 2));
            if (segmentLength < JPEG_MIN_SEGMENT_LENGTH)
            {
                break;
            }

            if (IsStartOfFrameMarker(marker) && offset + 7 <= content.Length)
            {
                var height = BinaryPrimitives.ReadUInt16BigEndian(content.Slice(offset + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(content.Slice(offset + 5, 2));

                return new ImageProbeResult(ProbedImageFormat.Jpeg, width, height);
            }

            offset += segmentLength;
        }

        return new ImageProbeResult(ProbedImageFormat.Jpeg, 0, 0);
    }

    /// <summary>SOF0-3, SOF5-7, SOF9-11 and SOF13-15. C4, C8 and CC are not frame headers.</summary>
    private static bool IsStartOfFrameMarker(byte marker) =>
        marker is >= 0xC0 and <= 0xCF && marker is not (0xC4 or 0xC8 or 0xCC);

    private static ImageProbeResult ProbeGif(ReadOnlySpan<byte> content)
    {
        if (content.Length < 10)
        {
            return new ImageProbeResult(ProbedImageFormat.Gif, 0, 0);
        }

        var width = BinaryPrimitives.ReadUInt16LittleEndian(content.Slice(6, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(content.Slice(8, 2));

        return new ImageProbeResult(ProbedImageFormat.Gif, width, height);
    }

    /// <summary>A negative height means a top-down BMP; only the magnitude is a dimension.</summary>
    private static ImageProbeResult ProbeBmp(ReadOnlySpan<byte> content)
    {
        if (content.Length < 26)
        {
            return new ImageProbeResult(ProbedImageFormat.Bmp, 0, 0);
        }

        var width = BinaryPrimitives.ReadInt32LittleEndian(content.Slice(18, 4));
        var height = BinaryPrimitives.ReadInt32LittleEndian(content.Slice(22, 4));

        // Math.Abs(int.MinValue) throws OverflowException — the one input it has no answer for —
        // and a 26-byte file is enough to hit it. That escaped the importer's catch filter and
        // abandoned every remaining file in a multi-select import, which is the opposite of what
        // a parser written specifically to survive hostile input is for.
        var magnitude = height == int.MinValue ? 0 : Math.Abs(height);

        return new ImageProbeResult(ProbedImageFormat.Bmp, Sanitise(width), Sanitise(magnitude));
    }

    /// <summary>WebP has three incompatible chunk layouts and each stores its size differently.</summary>
    private static ImageProbeResult ProbeWebp(ReadOnlySpan<byte> content)
    {
        if (content.Length < WEBP_HEADER_LENGTH)
        {
            return new ImageProbeResult(ProbedImageFormat.Webp, 0, 0);
        }

        var chunk = content.Slice(12, 4);

        if (chunk.SequenceEqual("VP8X"u8))
        {
            // Extended format: 24-bit canvas width and height, each stored minus one.
            var width = (content[24] | (content[25] << 8) | (content[26] << 16)) + 1;
            var height = (content[27] | (content[28] << 8) | (content[29] << 16)) + 1;
            return new ImageProbeResult(ProbedImageFormat.Webp, width, height);
        }

        if (chunk.SequenceEqual("VP8L"u8))
        {
            // Lossless: 14 bits of width-1 then 14 bits of height-1, packed little-endian from
            // offset 21, immediately after the 0x2F signature byte.
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(content.Slice(21, 4));
            var width = (int)(bits & 0x3FFF) + 1;
            var height = (int)((bits >> 14) & 0x3FFF) + 1;
            return new ImageProbeResult(ProbedImageFormat.Webp, width, height);
        }

        if (chunk.SequenceEqual("VP8 "u8))
        {
            // Lossy: the key-frame header puts 14-bit dimensions at 26 and 28, with the top two
            // bits of each holding a scaling factor that is not part of the size.
            var width = BinaryPrimitives.ReadUInt16LittleEndian(content.Slice(26, 2)) & 0x3FFF;
            var height = BinaryPrimitives.ReadUInt16LittleEndian(content.Slice(28, 2)) & 0x3FFF;
            return new ImageProbeResult(ProbedImageFormat.Webp, width, height);
        }

        return new ImageProbeResult(ProbedImageFormat.Webp, 0, 0);
    }

    /// <summary>A negative or absurd header value is reported as "unknown" rather than propagated.</summary>
    private static int Sanitise(int dimension) => dimension > 0 ? dimension : 0;
}
