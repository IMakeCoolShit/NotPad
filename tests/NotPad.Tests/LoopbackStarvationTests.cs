using System.Diagnostics;
using System.IO.Pipes;
using NotPad.Core;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>The "recording gets stuck" bug, reproduced against a real ffmpeg without a screen or a sound card.</summary>
/// <remarks>
/// <para>
/// A paced video source (<c>-re -f lavfi testsrc2</c>) stands in for the screen grabber, and the
/// system-audio pipe is fed exactly as the app feeds it while nothing is playing. With the old
/// pad-after-quiet writer (20 ms of zeros per ~290 ms) ffmpeg's muxer waits on the starved audio
/// and the 6 s clip takes about 29 s of wall time; with the clock-locked writer it takes about 6.
/// </para>
/// <para>
/// <b>The control is part of the test.</b> <see cref="LegacyPadderPattern_IsThrottled_ControlAsync"/>
/// asserts that the old feed really is throttled under this harness. If it ever stops being
/// throttled (a future ffmpeg that no longer interleaves strictly), the regression test above it
/// proves nothing and must be revisited rather than trusted.
/// </para>
/// </remarks>
public sealed class LoopbackStarvationTests
{
    private const int MEDIA_SECONDS = 6;
    private const int SAMPLE_RATE = 48_000;
    private const int CHANNELS = 2;

    /// <summary>Media time plus start-up and finalisation; the starved run needs about five times the media time.</summary>
    private const int UNTHROTTLED_LIMIT_MS = (MEDIA_SECONDS + 3) * 1000;

    /// <summary>Twice the media time: an unthrottled run is long finished by now.</summary>
    private const int CONTROL_OBSERVE_MS = 12_000;
    private const long DURATION_TOLERANCE_MS = 500;
    private const int LEGACY_PAD_MS = 20;
    private const int LEGACY_PERIOD_MS = 290;
    private const int PIPE_BUFFER_BYTES = 1 << 20;

    [Fact]
    public async Task SilentLoopback_ClockLockedWriter_DoesNotThrottleVideoAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var output = Path.Combine(directory, "starve.mp4");
            using var process = StartFfmpeg(TestFfmpeg.Path, "pipe:0", output);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var clock = Stopwatch.StartNew();

            using (ClockLockedPcmWriter writer = new(process.StandardInput.BaseStream, SAMPLE_RATE, CHANNELS, TimeProvider.System, NullLogSink.Instance, "test"))
            {
                writer.Start();
                await AssertExitsWithinAsync(process, UNTHROTTLED_LIMIT_MS, stderr);
            }

            Assert.True(clock.ElapsedMilliseconds < UNTHROTTLED_LIMIT_MS, $"took {clock.ElapsedMilliseconds} ms for {MEDIA_SECONDS} s of media");
            await AssertProgressiveDurationAsync(output, directory);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public async Task LegacyPadderPattern_IsThrottled_ControlAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var output = Path.Combine(directory, "legacy.mp4");
            using var process = StartFfmpeg(TestFfmpeg.Path, "pipe:0", output);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using CancellationTokenSource stop = new();
            var feeder = FeedLegacyPatternAsync(process.StandardInput.BaseStream, stop.Token);

            var exited = await WaitForExitAsync(process, CONTROL_OBSERVE_MS);

            await stop.CancelAsync();
            FfmpegProcess.TryKill(process);
            await process.WaitForExitAsync(CancellationToken.None);
            await feeder;
            await stderr;

            Assert.False(exited, "the pre-fix feed finished on time, so the regression test above is vacuous");
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public async Task SilentLoopback_OverNamedPipe_DoesNotThrottleVideoAsync()
    {
        if (!OperatingSystem.IsWindows() || TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var output = Path.Combine(directory, "pipe.mp4");
            var pipeName = "notpad-audio-test-" + Guid.NewGuid().ToString("N");
            NamedPipeServerStream pipe = new(
                pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.None, inBufferSize: 0, outBufferSize: PIPE_BUFFER_BYTES);
            using var process = StartFfmpeg(TestFfmpeg.Path, @"\\.\pipe\" + pipeName, output);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            var clock = Stopwatch.StartNew();

            await pipe.WaitForConnectionAsync(CancellationToken.None);
            using (ClockLockedPcmWriter writer = new(pipe, SAMPLE_RATE, CHANNELS, TimeProvider.System, NullLogSink.Instance, "test"))
            {
                writer.Start();
                await AssertExitsWithinAsync(process, UNTHROTTLED_LIMIT_MS, stderr);
            }

            Assert.True(clock.ElapsedMilliseconds < UNTHROTTLED_LIMIT_MS, $"took {clock.ElapsedMilliseconds} ms for {MEDIA_SECONDS} s of media");
            await AssertProgressiveDurationAsync(output, directory);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    private static Process StartFfmpeg(string ffmpeg, string audioInput, string output)
    {
        ProcessStartInfo start = new(ffmpeg)
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        string[] arguments =
        [
            "-hide_banner", "-loglevel", "error", "-y",
            "-re", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30",
            "-thread_queue_size", "512", "-f", "f32le", "-ar", "48000", "-ac", "2", "-i", audioInput,
            "-map", "0:v", "-map", "1:a", "-c:v", "libx264", "-preset", "ultrafast", "-g", "60", "-c:a", "aac",
            "-t", MEDIA_SECONDS.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", output
        ];
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return Process.Start(start) ?? throw new InvalidOperationException("ffmpeg could not be started.");
    }

    /// <summary>The pre-fix writer's behaviour with a silent device: one 20 ms buffer of zeros per wait of about 290 ms.</summary>
    private static async Task FeedLegacyPatternAsync(Stream sink, CancellationToken cancellationToken)
    {
        var silence = new byte[SAMPLE_RATE * CHANNELS * sizeof(float) * LEGACY_PAD_MS / 1000];
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await sink.WriteAsync(silence, cancellationToken);
                await sink.FlushAsync(cancellationToken);
                await Task.Delay(LEGACY_PERIOD_MS, cancellationToken);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // ffmpeg was killed, or the test stopped the feed.
        }
    }

    private static async Task<bool> WaitForExitAsync(Process process, int timeoutMs)
    {
        using CancellationTokenSource timeout = new(timeoutMs);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task AssertExitsWithinAsync(Process process, int timeoutMs, Task<string> stderr)
    {
        var exited = await WaitForExitAsync(process, timeoutMs);
        if (!exited)
        {
            FfmpegProcess.TryKill(process);
            await process.WaitForExitAsync(CancellationToken.None);
        }

        var errors = await stderr;
        Assert.True(exited, $"ffmpeg was still running after {timeoutMs} ms: the audio feed throttled the video. Stderr={errors}");
        Assert.Equal(0, process.ExitCode);
    }

    private static async Task AssertProgressiveDurationAsync(string output, string directory)
    {
        var finalized = await Mp4Finalizer.FinalizeAsync(
            TestFfmpeg.Path!, output, Path.Combine(directory, "final.part"), NullLogSink.Instance, CancellationToken.None);

        Assert.Equal(Mp4FinalizeOutcome.Progressive, finalized.Outcome);
        var layout = Mp4BoxInspector.Inspect(finalized.OutputPath!);
        Assert.InRange(layout.DurationMs, (MEDIA_SECONDS * 1000) - DURATION_TOLERANCE_MS, (MEDIA_SECONDS * 1000) + DURATION_TOLERANCE_MS);
    }
}
