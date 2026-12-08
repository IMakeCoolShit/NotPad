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
    public Task Mp4Source_Still_IsAFullSizePngAsync() =>
        WithSourceAsync(async source =>
        {
            var still = await source.GetStillAsync(1_500, CancellationToken.None);

            var probed = ImageProbe.Probe(still);
            Assert.Equal(ProbedImageFormat.Png, probed.Format);
            Assert.Equal((320, 240), (probed.Width, probed.Height));
        });

    [Fact]
    public void Mp4Source_StillArguments_TakeOneUnscaledFrameAsPng()
    {
        var arguments = Mp4FrameSource.StillArguments("in.mp4", 1_500).ToList();

        Assert.Equal("1.5", arguments[arguments.IndexOf("-ss") + 1]);
        Assert.Equal("png", arguments[arguments.IndexOf("-c:v") + 1]);
        Assert.Equal("1", arguments[arguments.IndexOf("-frames:v") + 1]);
        Assert.DoesNotContain("-vf", arguments);
    }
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
    public Task Mp4Source_ThumbnailRun_IsOnePicturePerMomentInOrderAsync() =>
        WithSourceAsync(async source =>
        {
            var codec = new SkiaImageCodec();
            List<byte[]> run = [];
            await foreach (var image in source.GetThumbnailsAsync(500, 500, 4, 60, CancellationToken.None))
            {
                run.Add(image);
            }

            Assert.Equal(4, run.Count);
            List<byte[]> single = [];
            for (var index = 0; index < run.Count; index++)
            {
                single.Add(await source.GetThumbnailAsync(500 + (index * 500), 60, CancellationToken.None));
            }

            // The n-th picture of the run is the n-th moment: closer to that moment's own grab than to any other's.
            for (var index = 0; index < run.Count; index++)
            {
                using var decoded = codec.Decode(run[index]);
                Assert.Equal((80, 60), (decoded.Width, decoded.Height));
                var distances = single.Select(grab => Distance(codec, run[index], grab)).ToList();
                Assert.Equal(index, distances.IndexOf(distances.Min()));
            }
        });

    [Fact]
    public Task Mp4Source_ThumbnailRunPastTheEnd_EndsEarlyWithoutAnErrorAsync() =>
        WithSourceAsync(async source =>
        {
            var count = 0;
            await foreach (var _ in source.GetThumbnailsAsync(2_000, 400, 10, 60, CancellationToken.None))
            {
                count++;
            }

            Assert.InRange(count, 1, 9);
        });

    [Fact]
    public Task Mp4Source_ThumbnailRun_CancelledStopsAtOnceAsync() =>
        WithSourceAsync(async source =>
        {
            using CancellationTokenSource cancel = new();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in source.GetThumbnailsAsync(0, 100, 29, 60, cancel.Token))
                {
                    await cancel.CancelAsync();
                }
            });

            Assert.True(clock.ElapsedMilliseconds < 5_000);
        });

    [Fact]
    public void Mp4Source_RunArguments_DecodeOnlyKeyframesForFarApartThumbnails()
    {
        var near = Mp4FrameSource.RunArguments("in.mp4", 1_500, 500, 8, 120).ToList();
        var far = Mp4FrameSource.RunArguments("in.mp4", 1_500, Mp4FrameSource.KEYFRAME_STEP_MS, 8, 120).ToList();

        Assert.DoesNotContain("-skip_frame", near);
        Assert.Equal("nokey", far[far.IndexOf("-skip_frame") + 1]);
        Assert.Equal("1.5", near[near.IndexOf("-ss") + 1]);
        Assert.Equal("4", near[near.IndexOf("-t") + 1]);
        Assert.Equal("8", near[near.IndexOf("-frames:v") + 1]);
        Assert.Equal("fps=fps=1000/500:start_time=0:round=up,scale=-2:'min(120,ih)'", near[near.IndexOf("-vf") + 1]);
        Assert.True(near.IndexOf("-ss") < near.IndexOf("-i"));
    }

    [Fact]
    public Task Mp4Source_Cancelled_ThrowsAsync() =>
        WithSourceAsync(async source =>
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => source.GetFrameAsync(500, new CancellationToken(canceled: true))));

    /// <summary>How different two pictures of one size look: the mean difference of their pixels' channels.</summary>
    private static double Distance(SkiaImageCodec codec, byte[] first, byte[] second)
    {
        using var a = codec.Decode(first);
        using var b = codec.Decode(second);
        var pixelsA = a.Bgra;
        var pixelsB = b.Bgra;
        long total = 0;
        var length = Math.Min(a.PixelByteLength, b.PixelByteLength);
        for (var index = 0; index < length; index++)
        {
            total += Math.Abs(pixelsA[index] - pixelsB[index]);
        }

        return (double)total / length;
    }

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
