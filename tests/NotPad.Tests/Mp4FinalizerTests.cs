using NotPad.Core;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>Turning a live, fragmented recording into a seekable MP4, with real ffmpeg.</summary>
public sealed class Mp4FinalizerTests
{
    private const int CLIP_SECONDS = 4;
    private const long DURATION_TOLERANCE_MS = 300;

    [Fact]
    public async Task FragmentedClip_BecomesProgressiveAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "live.mp4");
            await TestFfmpeg.MakeClipAsync(source, CLIP_SECONDS, 320, 240, 30, withAudio: true, fragmented: true, CancellationToken.None);
            Assert.True(Mp4BoxInspector.Inspect(source).IsFragmented);

            var result = await Mp4Finalizer.FinalizeAsync(TestFfmpeg.Path, source, Path.Combine(directory, "out.part"), NullLogSink.Instance, CancellationToken.None);

            Assert.Equal(Mp4FinalizeOutcome.Progressive, result.Outcome);
            var layout = Mp4BoxInspector.Inspect(result.OutputPath!);
            Assert.True(layout.MoovBeforeMdat);
            Assert.False(layout.IsFragmented);
            Assert.InRange(result.DurationMs, (CLIP_SECONDS * 1000) - DURATION_TOLERANCE_MS, (CLIP_SECONDS * 1000) + DURATION_TOLERANCE_MS);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public async Task FortyByteFile_IsUnreadable_AndStagingIsRemovedAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "tiny.mp4");
            await File.WriteAllBytesAsync(source, new byte[40], CancellationToken.None);
            var staging = Path.Combine(directory, "out.part");

            var result = await Mp4Finalizer.FinalizeAsync(TestFfmpeg.Path, source, staging, NullLogSink.Instance, CancellationToken.None);

            Assert.Equal(Mp4FinalizeOutcome.Unreadable, result.Outcome);
            Assert.Null(result.OutputPath);
            Assert.False(File.Exists(staging));
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public async Task CutShortFragmentedFile_IsStillUsableAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var whole = Path.Combine(directory, "whole.mp4");
            await TestFfmpeg.MakeClipAsync(whole, 6, 320, 240, 30, withAudio: true, fragmented: true, CancellationToken.None);
            var bytes = await File.ReadAllBytesAsync(whole, CancellationToken.None);
            var cut = Path.Combine(directory, "cut.mp4");
            await File.WriteAllBytesAsync(cut, bytes[..(bytes.Length * 60 / 100)], CancellationToken.None);
            var staging = Path.Combine(directory, "out.part");

            var result = await Mp4Finalizer.FinalizeAsync(TestFfmpeg.Path, cut, staging, NullLogSink.Instance, CancellationToken.None);

            Assert.Contains(result.Outcome, new[] { Mp4FinalizeOutcome.Progressive, Mp4FinalizeOutcome.ProgressiveVideoOnly, Mp4FinalizeOutcome.FragmentedAsIs });
            Assert.NotNull(result.OutputPath);
            Assert.True(File.Exists(result.OutputPath));
            if (result.Outcome == Mp4FinalizeOutcome.FragmentedAsIs)
            {
                Assert.False(File.Exists(staging));
            }
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public async Task FinalizedClip_HasTwoSecondKeyframesAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "live.mp4");
            await TestFfmpeg.MakeClipAsync(source, 6, 320, 240, 30, withAudio: false, fragmented: true, CancellationToken.None);
            var result = await Mp4Finalizer.FinalizeAsync(TestFfmpeg.Path, source, Path.Combine(directory, "out.part"), NullLogSink.Instance, CancellationToken.None);

            var run = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                ["-hide_banner", "-nostdin", "-skip_frame", "nokey", "-i", result.OutputPath!, "-vf", "showinfo", "-f", "null", "-"],
                TimeSpan.FromSeconds(30),
                null,
                64 * 1024,
                CancellationToken.None);

            Assert.True(run.Succeeded, run.StderrTail);
            Assert.Equal(3, run.StderrTail.Split("iskey:1").Length - 1);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
