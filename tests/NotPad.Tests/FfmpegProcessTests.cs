using System.Diagnostics;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>The one ffmpeg runner: no pipe deadlock, a timeout that kills, and cancellation honoured.</summary>
public sealed class FfmpegProcessTests
{
    private const int STDERR_FLOOD_BYTES = 64 * 1024;

    [Fact]
    public async Task VerboseStderrAndStdout_CompletesWithoutDeadlockAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        using MemoryStream stdout = new();
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path,
            ["-hide_banner", "-nostdin", "-v", "debug", "-f", "lavfi", "-i", "testsrc2=size=320x240:rate=30", "-t", "10", "-vf", "showinfo", "-f", "rawvideo", "pipe:1"],
            TimeSpan.FromSeconds(60),
            stdout,
            STDERR_FLOOD_BYTES * 2,
            CancellationToken.None);

        Assert.True(run.Succeeded, run.StderrTail);
        Assert.True(run.StderrTail.Length > STDERR_FLOOD_BYTES, $"stderr was only {run.StderrTail.Length} chars");
        Assert.True(stdout.Length > 0);
    }

    [Fact]
    public async Task EndlessInput_TimesOutAndIsKilledAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            // A live ffmpeg holds its output open without delete sharing, so a deletable file proves the process is gone.
            var output = Path.Combine(directory, "endless.nut");
            var clock = Stopwatch.StartNew();

            var run = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                ["-hide_banner", "-nostdin", "-re", "-f", "lavfi", "-i", "testsrc2=size=64x64:rate=5", "-f", "nut", output],
                TimeSpan.FromSeconds(1),
                null,
                CancellationToken.None);

            Assert.True(run.TimedOut);
            Assert.False(run.Succeeded);
            Assert.True(clock.ElapsedMilliseconds < 5_000, $"returned after {clock.ElapsedMilliseconds} ms");
            File.Delete(output);
            Assert.False(File.Exists(output));
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public async Task PreCancelledToken_IsCancelledWithoutStartingAsync()
    {
        using CancellationTokenSource cancelled = new();
        await cancelled.CancelAsync();

        var run = await FfmpegProcess.RunAsync("ffmpeg-that-does-not-exist.exe", ["-version"], TimeSpan.FromSeconds(5), null, cancelled.Token);

        Assert.True(run.Cancelled);
        Assert.False(run.Succeeded);
    }

    [Fact]
    public async Task CancelledMidRun_IsCancelledAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        using CancellationTokenSource cancellation = new(TimeSpan.FromMilliseconds(500));

        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path,
            ["-hide_banner", "-nostdin", "-re", "-f", "lavfi", "-i", "testsrc2=size=64x64:rate=5", "-f", "null", "-"],
            TimeSpan.FromSeconds(30),
            null,
            cancellation.Token);

        Assert.True(run.Cancelled);
        Assert.False(run.TimedOut);
    }
}
