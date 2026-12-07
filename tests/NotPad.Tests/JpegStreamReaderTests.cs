using NotPad.Core.Imaging;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>Splitting ffmpeg's run of JPEGs back into pictures, however the pipe chops the bytes up.</summary>
public sealed class JpegStreamReaderTests
{
    private const int WIDTH = 40;
    private const int HEIGHT = 30;

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(100_000)]
    public async Task ReadNext_ReturnsEachPictureWholeThenNullAsync(int chunkBytes)
    {
        var first = Jpeg(10);
        var second = Jpeg(200);
        ChunkedStream stream = new([.. first, .. second], chunkBytes);
        JpegStreamReader reader = new(stream);

        Assert.Equal(first, await reader.ReadNextAsync(CancellationToken.None));
        Assert.Equal(second, await reader.ReadNextAsync(CancellationToken.None));
        Assert.Null(await reader.ReadNextAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ReadNext_APictureCutShort_IsNotHandedOverAsync()
    {
        var whole = Jpeg(50);
        JpegStreamReader reader = new(new MemoryStream([.. whole, .. whole.AsSpan(0, whole.Length / 2)]));

        Assert.Equal(whole, await reader.ReadNextAsync(CancellationToken.None));
        Assert.Null(await reader.ReadNextAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ReadNext_SomethingElse_IsRefusedAsync()
    {
        JpegStreamReader reader = new(new MemoryStream([0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0]));

        await Assert.ThrowsAsync<InvalidDataException>(() => reader.ReadNextAsync(CancellationToken.None));
    }

    [Fact]
    public void CompleteLength_EndMarkerBytesInsideAHeader_DoNotEndThePicture()
    {
        // A comment segment holding FF D9: only walking the segments tells it from the real end.
        var picture = Jpeg(90);
        byte[] comment = [0xFF, 0xFE, 0x00, 0x06, 0xFF, 0xD9, 0xFF, 0xD9];
        byte[] withComment = [.. picture.AsSpan(0, 2), .. comment, .. picture.AsSpan(2)];

        Assert.Equal(withComment.Length, JpegStreamReader.CompleteLength(withComment));
        Assert.Equal(-1, JpegStreamReader.CompleteLength(withComment.AsSpan(0, withComment.Length - 1)));
    }

    [Fact]
    public async Task ReadNext_Cancelled_ThrowsAsync()
    {
        JpegStreamReader reader = new(new MemoryStream(Jpeg(1)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadNextAsync(new CancellationToken(canceled: true)));
    }

    private static byte[] Jpeg(byte shade)
    {
        var pixels = new byte[WIDTH * HEIGHT * 4];
        for (var index = 0; index < pixels.Length; index++)
        {
            pixels[index] = (byte)(shade + (index % 97));
        }

        return new SkiaImageCodec().EncodeJpeg(pixels, WIDTH, HEIGHT, WIDTH * 4, quality: 80, maxLongEdge: 0);
    }

    /// <summary>Hands over at most <paramref name="chunkBytes"/> per read, as a pipe may.</summary>
    private sealed class ChunkedStream(byte[] data, int chunkBytes) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunkBytes));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, chunkBytes)]);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, chunkBytes), cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunkBytes)], cancellationToken);
    }
}
