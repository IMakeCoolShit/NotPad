using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>The editor's preview pictures: the frame on screen at a moment, stepping, and the MP4 grab cache.</summary>
public sealed class VideoFrameSourceTests
{
    private const int WIDTH = 64;
    private const int HEIGHT = 48;
    private static readonly int[] _timestamps = [0, 100, 1_000, 1_100];
    private const int DURATION_MS = 2_000;

    [Fact]
    public async Task NxrecSource_GetFrame_ReturnsThePayloadOnScreenAsync()
    {
        using NxrecFrameSource source = new(RecordingReader.Open(WriteSource()));

        Assert.Equal(PayloadFor(1), await source.GetFrameAsync(500, CancellationToken.None));
        Assert.Equal(PayloadFor(0), await source.GetFrameAsync(0, CancellationToken.None));
        Assert.Equal(PayloadFor(3), await source.GetFrameAsync(DURATION_MS, CancellationToken.None));
        Assert.True(source.CanPlay);
        Assert.Equal(DURATION_MS, source.DurationMs);
        Assert.Equal((WIDTH, HEIGHT), (source.Width, source.Height));
    }

    [Fact]
    public void NxrecSource_StepMs_WalksFrameTimestamps()
    {
        using NxrecFrameSource source = new(RecordingReader.Open(WriteSource()));

        Assert.Equal(100, source.StepMs(0, 1));
        Assert.Equal(1_000, source.StepMs(500, 1));
        Assert.Equal(1_100, source.StepMs(1_100, 1));
        Assert.Equal(1_000, source.StepMs(1_100, -1));
        Assert.Equal(100, source.StepMs(500, -1));
        Assert.Equal(0, source.StepMs(100, -1));
        Assert.Equal(0, source.StepMs(0, -1));
    }

    [Fact]
    public void NxrecSource_FrameKey_IsTheSameWhileOnePictureIsOnScreen()
    {
        using NxrecFrameSource source = new(RecordingReader.Open(WriteSource()));

        Assert.Equal(source.FrameKeyAt(100), source.FrameKeyAt(999));
        Assert.NotEqual(source.FrameKeyAt(999), source.FrameKeyAt(1_000));
        Assert.Equal(source.FrameKeyAt(1_100), source.FrameKeyAt(DURATION_MS));
    }

    [Fact]
    public void NxrecSource_DisposesReader()
    {
        var reader = RecordingReader.Open(WriteSource());
        NxrecFrameSource source = new(reader);

        source.Dispose();

        Assert.Throws<ObjectDisposedException>(() => reader.ReadFramePayload(0));
    }

    [Fact]
    public void Mp4Source_StepMs_UsesAFixedGridClamped()
    {
        using Mp4FrameSource source = new("ffmpeg", "in.mp4", 1_050, 320, 240, NullLogSink.Instance);

        Assert.Equal(100, source.StepMs(0, 1));
        Assert.Equal(1_050, source.StepMs(1_000, 1));
        Assert.Equal(0, source.StepMs(50, -1));
        Assert.False(source.CanPlay);
    }

    [Fact]
    public Task Mp4Source_GetFrame_ReturnsAJpegAsync() =>
        WithSourceAsync(async source =>
        {
            var image = await source.GetFrameAsync(1_500, CancellationToken.None);

            Assert.True(image.Length > 2);
            Assert.Equal(0xFF, image[0]);
            Assert.Equal(0xD8, image[1]);
            Assert.Equal((320, 240), (source.Width, source.Height));
            Assert.InRange(source.DurationMs, 2_900, 3_100);
        });

    [Fact]
    public Task Mp4Source_Thumbnail_IsASmallJpegKeptOutOfThePreviewCacheAsync() =>
        WithSourceAsync(async source =>
        {
            var thumbnail = await source.GetThumbnailAsync(1_500, 60, CancellationToken.None);
            var again = await source.GetThumbnailAsync(1_500, 60, CancellationToken.None);
            var full = await source.GetFrameAsync(1_500, CancellationToken.None);

            using var decoded = new SkiaImageCodec().Decode(thumbnail);
            Assert.Equal((80, 60), (decoded.Width, decoded.Height));
            Assert.NotSame(thumbnail, again);
            Assert.True(full.Length > thumbnail.Length);
        });

    [Fact]
    public void Mp4Source_GrabArguments_ScaleOnlyAThumbnailAndNeverUp()
    {
        var full = Mp4FrameSource.GrabArguments("in.mp4", 1_500, maxHeight: null);
        var small = Mp4FrameSource.GrabArguments("in.mp4", 1_500, maxHeight: 120);

        Assert.DoesNotContain("-vf", full);
        Assert.Equal("scale=-2:'min(120,ih)'", small[small.ToList().IndexOf("-vf") + 1]);
        Assert.Equal("1.5", small[small.ToList().IndexOf("-ss") + 1]);
    }

    [Fact]
    public async Task NxrecSource_Thumbnail_IsTheFramesOwnPictureAsync()
    {
        using NxrecFrameSource source = new(RecordingReader.Open(WriteSource()));

        IVideoFrameSource frames = source;
        Assert.Equal(PayloadFor(1), await frames.GetThumbnailAsync(500, 60, CancellationToken.None));
    }

    [Fact]
    public Task Mp4Source_SecondCall_IsCachedAsync() =>
        WithSourceAsync(async source =>
        {
            var first = await source.GetFrameAsync(1_000, CancellationToken.None);
            var second = await source.GetFrameAsync(1_000, CancellationToken.None);

            Assert.Same(first, second);
        });

    [Fact]
    public Task Mp4Source_MomentBetweenFrames_ShowsTheFrameACutThereWouldStartWithAsync() =>
        WithSourceAsync(async source =>
        {
            // 30 fps: frames at 1000 and 1033 ms. A cut marked at 1030 keeps frames from 1033, so that is the picture.
            var atFrame = await source.GetFrameAsync(1_000, CancellationToken.None);
            var justBefore = await source.GetFrameAsync(1_030, CancellationToken.None);
            var nextFrame = await source.GetFrameAsync(1_033, CancellationToken.None);

            Assert.NotEqual(atFrame, justBefore);
            Assert.Equal(nextFrame, justBefore);
        });

    [Fact]
    public Task Mp4Source_Cancelled_ThrowsAsync() =>
        WithSourceAsync(async source =>
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => source.GetFrameAsync(500, new CancellationToken(canceled: true))));

    private static byte[] PayloadFor(int index) => [.. Enumerable.Range(0, 8 + index).Select(offset => (byte)(index * 7 + offset))];

    private static MemoryStream WriteSource()
    {
        MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, WIDTH, HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < _timestamps.Length; index++)
            {
                writer.WriteFrame(_timestamps[index], PayloadFor(index));
            }

            writer.Complete(DURATION_MS);
        }

        stream.Position = 0;
        return stream;
    }

    private static async Task WithSourceAsync(Func<Mp4FrameSource, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var path = Path.Combine(directory, "rec.mp4");
            await TestFfmpeg.MakeClipAsync(path, 3, 320, 240, 30, withAudio: false, fragmented: false, CancellationToken.None);
            using var source = await Mp4FrameSource.OpenAsync(TestFfmpeg.Path, path, NullLogSink.Instance, CancellationToken.None);
            await body(source);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
