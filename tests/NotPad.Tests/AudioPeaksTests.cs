using NotPad.Core;
using NotPad.Core.Recording.Editing.Sound;
using Xunit;

namespace NotPad.Tests;

/// <summary>The sound lane's waveform: folding samples into peaks, and reading them from real MP4s with ffmpeg.</summary>
public sealed class AudioPeaksTests
{
    private const int CLIP_SECONDS = 3;

    [Fact]
    public void Accumulator_PlacesSamplesInBucketsByTheirShareOfTheLength()
    {
        PeakAccumulator accumulator = new(bucketCount: 4, expectedSamples: 8);

        accumulator.Add([0.1f, -0.2f, 0.5f, 0.3f, -0.9f, 0.0f, 0.25f, -0.25f]);
        var peaks = accumulator.ToPeaks(800);

        Assert.Equal(4, peaks.BucketCount);
        Assert.Equal((-0.2f, 0.1f), (peaks.MinimumAt(0), peaks.MaximumAt(0)));
        Assert.Equal((0f, 0.5f), (peaks.MinimumAt(1), peaks.MaximumAt(1)));
        Assert.Equal((-0.9f, 0f), (peaks.MinimumAt(2), peaks.MaximumAt(2)));
        Assert.Equal((-0.25f, 0.25f), (peaks.MinimumAt(3), peaks.MaximumAt(3)));
        Assert.Equal(0.9f, peaks.Loudest);
    }

    [Fact]
    public void Accumulator_SamplesPastTheExpectedLength_GoInTheLastBucket()
    {
        PeakAccumulator accumulator = new(bucketCount: 2, expectedSamples: 2);

        accumulator.Add([0.1f, 0.1f, 0.7f, -0.6f]);
        var peaks = accumulator.ToPeaks(100);

        Assert.Equal(0.1f, peaks.MaximumAt(0));
        Assert.Equal((-0.6f, 0.7f), (peaks.MinimumAt(1), peaks.MaximumAt(1)));
        Assert.Equal(4, accumulator.SamplesSeen);
    }

    [Fact]
    public void Accumulator_ClampsSpikesAndIgnoresNaN()
    {
        PeakAccumulator accumulator = new(bucketCount: 1, expectedSamples: 3);

        accumulator.Add([float.NaN, 4f, float.NegativeInfinity]);
        var peaks = accumulator.ToPeaks(100);

        Assert.Equal((0f, 1f), (peaks.MinimumAt(0), peaks.MaximumAt(0)));
    }

    [Fact]
    public void Accumulator_Bytes_SplitAcrossWrites_ReadAsWholeSamples()
    {
        PeakAccumulator accumulator = new(bucketCount: 1, expectedSamples: 2);
        var pcm = new byte[8];
        BitConverter.TryWriteBytes(pcm.AsSpan(0, 4), 0.5f);
        BitConverter.TryWriteBytes(pcm.AsSpan(4, 4), -0.75f);

        // Split mid-sample twice: 3 + 2 + 3 bytes.
        accumulator.AddBytes(pcm.AsSpan(0, 3));
        accumulator.AddBytes(pcm.AsSpan(3, 2));
        accumulator.AddBytes(pcm.AsSpan(5, 3));
        var peaks = accumulator.ToPeaks(100);

        Assert.Equal(2, accumulator.SamplesSeen);
        Assert.Equal((-0.75f, 0.5f), (peaks.MinimumAt(0), peaks.MaximumAt(0)));
    }

    [Fact]
    public void Peaks_Between_SpansEveryBucketTheMomentsTouch()
    {
        AudioPeaks peaks = new([-0.1f, -0.5f, -0.2f, 0f], [0.1f, 0.2f, 0.8f, 0f], 400);

        Assert.Equal((-0.1f, 0.1f), peaks.Between(0, 100));
        Assert.Equal((-0.5f, 0.8f), peaks.Between(150, 250));
        Assert.Equal((0f, 0f), peaks.Between(390, 400));

        // Past either end is clamped rather than thrown.
        Assert.Equal((-0.1f, 0.1f), peaks.Between(-50, 10));
        Assert.Equal((0f, 0f), peaks.Between(500, 600));
    }

    [Fact]
    public void SaysNoAudio_ReadsFfmpegsMapError()
    {
        Assert.True(AudioPeakReader.SaysNoAudio("Stream map '0:a:0' matches no streams.\nTo ignore this, add a trailing '?' to the map."));
        Assert.False(AudioPeakReader.SaysNoAudio("Invalid data found when processing input"));
    }

    [Fact]
    public void BucketCount_GrowsWithTheRecordingSoAZoomedLaneKeepsItsShape()
    {
        Assert.Equal(AudioPeakReader.MIN_BUCKET_COUNT, AudioPeakReader.BucketCountFor(3_000));
        Assert.Equal(12_000, AudioPeakReader.BucketCountFor(60_000));
        Assert.Equal(AudioPeakReader.MAX_BUCKET_COUNT, AudioPeakReader.BucketCountFor(24 * 3_600_000L));
    }

    [Fact]
    public async Task Read_ClipWithATone_GivesALoudWaveformAcrossItsLengthAsync()
    {
        await WithClipAsync(withAudio: true, async path =>
        {
            var result = await AudioPeakReader.ReadAsync(TestFfmpeg.Path!, path, CLIP_SECONDS * 1_000, NullLogSink.Instance, CancellationToken.None);

            Assert.Equal(AudioPeaksOutcome.Read, result.Outcome);
            var peaks = Assert.IsType<AudioPeaks>(result.Peaks);
            Assert.Equal(AudioPeakReader.BucketCountFor(CLIP_SECONDS * 1_000), peaks.BucketCount);

            // lavfi's sine is at 1/8 full scale; every part of the clip has it.
            Assert.InRange(peaks.Loudest, 0.08f, 0.2f);
            Assert.True(peaks.Between(0, 500).Maximum > 0.05f);
            Assert.True(peaks.Between(2_000, 2_500).Maximum > 0.05f);
            Assert.True(peaks.Between(2_000, 2_500).Minimum < -0.05f);
        });
    }

    [Fact]
    public async Task Read_ClipWithoutSound_SaysSoRatherThanFailingAsync()
    {
        await WithClipAsync(withAudio: false, async path =>
        {
            var result = await AudioPeakReader.ReadAsync(TestFfmpeg.Path!, path, CLIP_SECONDS * 1_000, NullLogSink.Instance, CancellationToken.None);

            Assert.Equal(AudioPeaksOutcome.NoAudio, result.Outcome);
            Assert.Null(result.Peaks);
        });
    }

    [Fact]
    public async Task Read_SecondTime_IsCachedAsync()
    {
        await WithClipAsync(withAudio: true, async path =>
        {
            var first = await AudioPeakReader.ReadAsync(TestFfmpeg.Path!, path, CLIP_SECONDS * 1_000, NullLogSink.Instance, CancellationToken.None);
            var second = await AudioPeakReader.ReadAsync(TestFfmpeg.Path!, path, CLIP_SECONDS * 1_000, NullLogSink.Instance, CancellationToken.None);

            Assert.Same(first.Peaks, second.Peaks);
        });
    }

    [Fact]
    public async Task Read_Cancelled_ThrowsAsync()
    {
        await WithClipAsync(withAudio: true, async path =>
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => AudioPeakReader.ReadAsync(TestFfmpeg.Path!, path + ".other", CLIP_SECONDS * 1_000, NullLogSink.Instance, new CancellationToken(canceled: true))));
    }

    [Fact]
    public async Task Read_MissingFfmpeg_FailsQuietlyAsync()
    {
        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var result = await AudioPeakReader.ReadAsync(
                Path.Combine(directory, "no-such-ffmpeg.exe"), Path.Combine(directory, "in.mp4"), 1_000, NullLogSink.Instance, CancellationToken.None);

            Assert.Equal(AudioPeaksOutcome.Failed, result.Outcome);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    private static async Task WithClipAsync(bool withAudio, Func<string, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var path = Path.Combine(directory, "rec.mp4");
            await TestFfmpeg.MakeClipAsync(path, CLIP_SECONDS, 160, 120, 30, withAudio, fragmented: false, CancellationToken.None);
            await body(path);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
