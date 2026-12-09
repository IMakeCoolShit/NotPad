using System.Text;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// A fragmented MP4 whose boxes carry no length at all (mvhd says zero and there is no mehd), as stock-video sites and
/// some phones save: the editor still opens it, its length read from ffmpeg's listing.
/// </summary>
/// <remarks>Skipped (passing) without ffmpeg, as every ffmpeg test is.</remarks>
public sealed class Mp4FrameSourceLengthTests
{
    private const int CLIP_SECONDS = 4;
    private const long LENGTH_SLACK_MS = 100;

    [Fact]
    public async Task OpenAsync_FragmentedFileWithNoLengthInItsBoxes_TakesTheLengthFromFfmpegAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var path = Path.Combine(directory, "stock.mp4");
            await TestFfmpeg.MakeClipAsync(path, CLIP_SECONDS, 320, 240, 25, withAudio: false, fragmented: true, CancellationToken.None);
            ForgetFragmentedLength(path);
            Assert.True(Mp4BoxInspector.Inspect(path).DurationMs <= 0, "the clip should have no length in its boxes, as the stock file had none");

            using var frames = await Mp4FrameSource.OpenAsync(TestFfmpeg.Path, path, NullLogSink.Instance, CancellationToken.None);

            Assert.InRange(frames.DurationMs, (CLIP_SECONDS * 1_000) - LENGTH_SLACK_MS, (CLIP_SECONDS * 1_000) + LENGTH_SLACK_MS);
            Assert.Equal(320, frames.Width);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public async Task OpenAsync_NotAnMp4AtAll_StillSaysTheLengthCannotBeReadAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var path = Path.Combine(directory, "broken.mp4");
            await File.WriteAllBytesAsync(path, Encoding.ASCII.GetBytes("not a video at all"));

            await Assert.ThrowsAsync<RecordingEditException>(() => Mp4FrameSource.OpenAsync(TestFfmpeg.Path, path, NullLogSink.Instance, CancellationToken.None));
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    /// <summary>Turns the movie-extends header (the fragmented length) into padding, leaving mvhd's zero as the only length.</summary>
    private static void ForgetFragmentedLength(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var mehd = Encoding.ASCII.GetBytes("mehd");
        var at = bytes.AsSpan().IndexOf(mehd);
        if (at >= 0)
        {
            Encoding.ASCII.GetBytes("free").CopyTo(bytes, at);
            File.WriteAllBytes(path, bytes);
        }
    }
}
