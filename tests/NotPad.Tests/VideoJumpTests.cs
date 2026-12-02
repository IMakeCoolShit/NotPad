using NotPad.Core;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>"Jump to 01:42" clips: stream-copied from the keyframe, reused, and swept only when old.</summary>
public sealed class VideoJumpTests
{
    private const long POSITION_MS = 5_000;

    [Fact]
    public async Task NoFfmpeg_FailsWithTheReasonAsync()
    {
        var result = await VideoJump.BuildAsync(null, "x.mp4", POSITION_MS, Path.GetTempPath(), NullLogSink.Instance, CancellationToken.None);

        Assert.Equal(VideoJumpFailure.NoFfmpeg, result.Failure);
        Assert.Null(result.ClipPath);
    }

    [Fact]
    public async Task ZeroPosition_ReturnsTheSourceAsync()
    {
        var result = await VideoJump.BuildAsync(null, "x.mp4", 0, Path.GetTempPath(), NullLogSink.Instance, CancellationToken.None);

        Assert.Equal("x.mp4", result.ClipPath);
    }

    [Fact]
    public async Task Jump_StartsAtMostOneGopEarly_AndIsReusedAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "rec.mp4");
            await TestFfmpeg.MakeClipAsync(source, 10, 320, 240, 30, withAudio: true, fragmented: false, CancellationToken.None);
            var temp = Path.Combine(directory, "jumps");

            var first = await VideoJump.BuildAsync(TestFfmpeg.Path, source, POSITION_MS, temp, NullLogSink.Instance, CancellationToken.None);

            Assert.Equal(VideoJumpFailure.None, first.Failure);
            Assert.InRange(Mp4BoxInspector.Inspect(first.ClipPath!).DurationMs, 5_000, 7_000);
            Assert.Empty(Directory.GetFiles(temp, "*.part"));

            var writtenAt = File.GetLastWriteTimeUtc(first.ClipPath!);
            var second = await VideoJump.BuildAsync(TestFfmpeg.Path, source, POSITION_MS, temp, NullLogSink.Instance, CancellationToken.None);

            Assert.Equal(first.ClipPath, second.ClipPath);
            Assert.Equal(writtenAt, File.GetLastWriteTimeUtc(second.ClipPath!));
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public async Task OldClips_AreSwept_FreshOnesKeptAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "rec.mp4");
            await TestFfmpeg.MakeClipAsync(source, 4, 160, 120, 30, withAudio: false, fragmented: false, CancellationToken.None);
            var temp = Path.Combine(directory, "jumps");
            Directory.CreateDirectory(temp);
            var stale = Path.Combine(temp, "jump-old-1-2-3.mp4");
            var fresh = Path.Combine(temp, "jump-new-1-2-3.mp4");
            await File.WriteAllBytesAsync(stale, [1], CancellationToken.None);
            await File.WriteAllBytesAsync(fresh, [1], CancellationToken.None);
            File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddMinutes(-61));

            var result = await VideoJump.BuildAsync(TestFfmpeg.Path, source, 2_000, temp, NullLogSink.Instance, CancellationToken.None);

            Assert.Equal(VideoJumpFailure.None, result.Failure);
            Assert.False(File.Exists(stale));
            Assert.True(File.Exists(fresh));
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
