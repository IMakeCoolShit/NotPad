using System.Buffers.Binary;
using NotPad.Core;
using NotPad.Core.Imaging;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers the one type in the application that talks to SkiaSharp.</summary>
/// <remarks>
/// <para>
/// <b>The decompression-bomb ceiling is the test that matters.</b> A PNG declaring 30000 x 30000
/// of all-zero image data is under a hundred kilobytes on disk, so every byte-size check in the
/// application waves it through, and the decode then asks for 3.6 gigapixels. The attachment
/// service refuses it from the probe before anything is stored; this is the second line, and the
/// only one that covers a JPEG frame arriving from inside a <c>.nxrec</c>, which never passes
/// through the importer at all.
/// </para>
/// <para>
/// <b>This class is the only one that needs a working native imaging stack.</b> SkiaSharp's
/// <c>libSkiaSharp.so</c> needs <c>libfontconfig.so.1</c>, which the <c>.deb</c> declares as a
/// dependency and which a bare <c>mcr.microsoft.com/dotnet/sdk</c> image does not have. Every
/// other test class was made independent of it, because a test about attachment bookkeeping or
/// about a bounded channel failing with a message about <c>libSkiaSharp</c> points at the wrong
/// component. Here the dependency is the subject rather than an accident.
/// </para>
/// </remarks>
public sealed class SkiaImageCodecTests
{
    private const int WIDTH = 48;
    private const int HEIGHT = 32;

    private const int IHDR_TYPE_OFFSET = 12;
    private const int IHDR_WIDTH_OFFSET = 16;
    private const int IHDR_HEIGHT_OFFSET = 20;
    private const int IHDR_CRC_OFFSET = 29;

    /// <summary>The chunk type plus its 13 data bytes, which is what a PNG chunk CRC covers.</summary>
    private const int IHDR_CRC_COVERED_LENGTH = 17;

    private const ushort EXIF_ORIENTATION_ROTATE_90_CW = 6;
    private const int JPEG_SOI_LENGTH = 2;
    private const byte RED_THRESHOLD = 0xC0;
    private const byte BLUE_THRESHOLD = 0x40;

    private readonly SkiaImageCodec _codec = new();

    [Fact]
    public void EncodePng_ThenDecode_RoundTripsTheSurface()
    {
        var pixels = MakeSurface(WIDTH, HEIGHT);

        var png = _codec.EncodePng(pixels, WIDTH, HEIGHT, WIDTH * 4, maxLongEdge: 0);

        using var decoded = _codec.Decode(png);

        Assert.Equal(WIDTH, decoded.Width);
        Assert.Equal(HEIGHT, decoded.Height);
        Assert.Equal(decoded.Stride * decoded.Height, decoded.PixelByteLength);
        Assert.True(
            decoded.Bgra.Length >= decoded.PixelByteLength,
            "the buffer is pooled, so it is at least the size asked for and usually larger");
    }

    [Fact]
    public void Decode_AfterDispose_RefusesRatherThanHandingBackAReturnedBuffer()
    {
        var png = _codec.EncodePng(MakeSurface(WIDTH, HEIGHT), WIDTH, HEIGHT, WIDTH * 4, maxLongEdge: 0);

        var decoded = _codec.Decode(png);
        decoded.Dispose();

        // Reading a buffer that is back in the pool would hand out pixels another decode is
        // already writing into, which is the failure mode pooling has and allocation does not.
        Assert.Throws<ObjectDisposedException>(() => decoded.Bgra);
    }

    [Fact]
    public void EncodePng_WithALongEdgeCap_DownscalesRatherThanIgnoringIt()
    {
        // The recorder writes its header from GetEncodedSize, so a PNG-codec recording whose
        // frames were not downscaled declared one size and stored another.
        var png = _codec.EncodePng(MakeSurface(WIDTH, HEIGHT), WIDTH, HEIGHT, WIDTH * 4, maxLongEdge: 24);

        using var decoded = _codec.Decode(png);

        Assert.Equal(_codec.GetEncodedSize(WIDTH, HEIGHT, 24), (decoded.Width, decoded.Height));
        Assert.Equal(24, decoded.Width);
    }

    [Fact]
    public void GetEncodedSize_LongEdgeUnderTheCap_IsUnchanged()
    {
        Assert.Equal((WIDTH, HEIGHT), _codec.GetEncodedSize(WIDTH, HEIGHT, 1920));
        Assert.Equal((WIDTH, HEIGHT), _codec.GetEncodedSize(WIDTH, HEIGHT, 0));
    }

    [Fact]
    public void MakeThumbnailPng_FitsInsideTheRequestedEdge()
    {
        var png = _codec.EncodePng(MakeSurface(WIDTH, HEIGHT), WIDTH, HEIGHT, WIDTH * 4, maxLongEdge: 0);

        var thumbnail = _codec.MakeThumbnailPng(png, AppConstants.THUMBNAIL_MAX_EDGE);

        using var decoded = _codec.Decode(thumbnail);

        Assert.True(Math.Max(decoded.Width, decoded.Height) <= AppConstants.THUMBNAIL_MAX_EDGE);
    }

    [Fact]
    public void Decode_HeaderClaimingMorePixelsThanTheCeiling_IsRefusedBeforeTheDecode()
    {
        var bomb = MakeBombClaiming(30000, 30000);

        var exception = Assert.Throws<ImageDecodeException>(() => _codec.Decode(bomb));

        Assert.Contains("will decode", exception.Message, StringComparison.Ordinal);
        Assert.Contains("30000x30000", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Decode_LargeButWithinTheCeiling_IsNotRefused()
    {
        // The ceiling is generous on purpose — an eight-monitor 4K wall is 15360 px wide — so a
        // size that is merely large must still go through. A cap that rejects real screenshots
        // would be found by users rather than by attackers.
        var large = MakeBombClaiming(2048, 2048);

        using var decoded = _codec.Decode(large);

        Assert.Equal(2048, decoded.Width);
        Assert.Equal(2048, decoded.Height);
    }

    [Theory]
    [InlineData(1, "top")]
    [InlineData(2, "top")]
    [InlineData(3, "bottom")]
    [InlineData(4, "bottom")]
    [InlineData(5, "left")]
    [InlineData(6, "right")]
    [InlineData(7, "right")]
    [InlineData(8, "left")]
    public void Decode_JpegWithExifOrientation_ComesOutUpright(ushort orientation, string bandEdge)
    {
        // Stored landscape with a red band along the top. Orientation 6 is how a phone held
        // upright writes a portrait photo: "turn 90 degrees clockwise to view".
        var jpeg = WithExifOrientation(MakeTopBandedJpeg(WIDTH, HEIGHT), orientation);

        using var decoded = _codec.Decode(jpeg);

        var swapsEdges = orientation >= 5;
        Assert.Equal(swapsEdges ? (HEIGHT, WIDTH) : (WIDTH, HEIGHT), (decoded.Width, decoded.Height));

        (int X, int Y) band = bandEdge switch
        {
            "top" => (decoded.Width / 2, 1),
            "bottom" => (decoded.Width / 2, decoded.Height - 2),
            "left" => (1, decoded.Height / 2),
            _ => (decoded.Width - 2, decoded.Height / 2)
        };
        var opposite = (decoded.Width - 1 - band.X, decoded.Height - 1 - band.Y);

        Assert.True(IsRed(decoded, band.X, band.Y), $"the red band should be along the {bandEdge}");
        Assert.False(IsRed(decoded, opposite.Item1, opposite.Item2), "the opposite edge should not be red");
    }

    [Fact]
    public void MakeThumbnailPng_JpegRotatedByExif_IsUprightToo()
    {
        var jpeg = WithExifOrientation(MakeTopBandedJpeg(WIDTH, HEIGHT), EXIF_ORIENTATION_ROTATE_90_CW);

        using var thumbnail = _codec.Decode(_codec.MakeThumbnailPng(jpeg, AppConstants.THUMBNAIL_MAX_EDGE));

        Assert.True(thumbnail.Height > thumbnail.Width, "a portrait photo's thumbnail should be portrait");
    }

    [Fact]
    public void Decode_EmptyBuffer_IsRefused()
    {
        Assert.Throws<ImageDecodeException>(() => _codec.Decode([]));
    }

    [Fact]
    public void Decode_BytesThatAreNotAnImage_IsRefused()
    {
        Assert.Throws<ImageDecodeException>(() => _codec.Decode("not an image, not even a little"u8));
    }

    [Fact]
    public void EncodeJpeg_StrideTooSmallForTheWidth_IsRefused()
    {
        Assert.Throws<ArgumentException>(
            () => _codec.EncodeJpeg(MakeSurface(WIDTH, HEIGHT), WIDTH, HEIGHT, (WIDTH * 4) - 1, quality: 70, maxLongEdge: 0));
    }

    private static bool IsRed(DecodedImage image, int x, int y)
    {
        var offset = (y * image.Stride) + (x * 4);
        return image.Bgra[offset + 2] > RED_THRESHOLD && image.Bgra[offset] < BLUE_THRESHOLD;
    }

    /// <summary>A JPEG whose top quarter is red and the rest blue, so a rotation shows where the band went.</summary>
    private byte[] MakeTopBandedJpeg(int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];

        for (var y = 0; y < height; y++)
        {
            var isBand = y < height / 4;
            for (var x = 0; x < width; x++)
            {
                var offset = (y * stride) + (x * 4);
                pixels[offset] = isBand ? (byte)0x00 : (byte)0xFF;
                pixels[offset + 2] = isBand ? (byte)0xFF : (byte)0x00;
                pixels[offset + 3] = 0xFF;
            }
        }

        return _codec.EncodeJpeg(pixels, width, height, stride, quality: 95, maxLongEdge: 0);
    }

    /// <summary>Inserts a minimal EXIF APP1 segment carrying only an orientation tag right after the JPEG's SOI marker.</summary>
    private static byte[] WithExifOrientation(byte[] jpeg, ushort orientation)
    {
        byte[] app1 =
        [
            0xFF, 0xE1, 0x00, 0x22,
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0x00, 0x00,
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08,
            0x00, 0x01,
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, (byte)(orientation >> 8), (byte)orientation, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00
        ];

        return [.. jpeg.AsSpan(0, JPEG_SOI_LENGTH), .. app1, .. jpeg.AsSpan(JPEG_SOI_LENGTH)];
    }

    private static byte[] MakeSurface(int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];

        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = (byte)(index % 251);
            pixels[index + 1] = 0x40;
            pixels[index + 2] = 0x80;
            pixels[index + 3] = 0xFF;
        }

        return pixels;
    }

    /// <summary>
    /// A structurally complete, tiny PNG whose IHDR has been rewritten to claim
    /// <paramref name="width"/> x <paramref name="height"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// That is the whole attack, and it costs the attacker nothing: the declared size is what the
    /// decoder allocates for, and a real bomb — an all-zero image, which compresses to almost
    /// nothing — is barely larger than this.
    /// </para>
    /// <para>
    /// Built by re-heading a real PNG rather than by hand, because Skia's codec has to be able to
    /// open the file for the header check to see anything at all. A bare signature and IHDR are
    /// not enough for it, so a hand-built stub would have tested the fall-through path and quietly
    /// proved nothing about the ceiling.
    /// </para>
    /// </remarks>
    private byte[] MakeBombClaiming(int width, int height)
    {
        var png = _codec.EncodePng(MakeSurface(8, 8), 8, 8, 8 * 4, maxLongEdge: 0);

        // IHDR is always the first chunk: 8-byte signature, 4-byte length, then the chunk type at
        // 12, width at 16, height at 20, and the chunk CRC over bytes 12..28 at 29.
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(IHDR_WIDTH_OFFSET, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(IHDR_HEIGHT_OFFSET, 4), height);
        BinaryPrimitives.WriteUInt32BigEndian(
            png.AsSpan(IHDR_CRC_OFFSET, 4),
            Crc32.Compute(png.AsSpan(IHDR_TYPE_OFFSET, IHDR_CRC_COVERED_LENGTH)));

        return png;
    }
}
