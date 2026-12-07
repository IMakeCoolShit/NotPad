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

    [Fact]
    public async Task Cancel_FromAThreadWhoseContinuationsNeverRun_StillKillsFfmpegAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        var previous = SynchronizationContext.Current;
        using CancellationTokenSource cancellation = new();
        try
        {
            // The app exiting mid-save: the caller's context stops running continuations, so only a kill made inside
            // Cancel() itself can stop ffmpeg. A live ffmpeg holds its output without delete sharing.
            var output = Path.Combine(directory, "orphan.nut");
            SynchronizationContext.SetSynchronizationContext(new NeverRunsContext());
            _ = FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                ["-hide_banner", "-nostdin", "-re", "-f", "lavfi", "-i", "testsrc2=size=64x64:rate=5", "-t", "6", "-f", "nut", output],
                TimeSpan.FromSeconds(30),
                null,
                cancellation.Token);
            SynchronizationContext.SetSynchronizationContext(previous);

            await WaitUntilAsync(() => File.Exists(output));
            await cancellation.CancelAsync();

            await WaitUntilAsync(() => TryDelete(output));
            Assert.False(File.Exists(output));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.ElapsedMilliseconds < 2_500, "ffmpeg was still running");
            await Task.Delay(50);
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>A context that accepts continuations and never runs them, like a dispatcher that has shut down.</summary>
    private sealed class NeverRunsContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
        {
        }
    }
}
