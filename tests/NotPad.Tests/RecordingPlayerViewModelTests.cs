using Avalonia.Headless;
using Avalonia.Media.Imaging;
using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Frame stepping and the decoded-frame cache of the recording player.</summary>
public sealed class RecordingPlayerViewModelTests
{
    private const int SMALL_EDGE = 64;
    private const int FRAME_SPACING_MS = 100;
    private const int WAIT_ATTEMPTS = 500;
    private const int WAIT_STEP_MS = 10;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    private readonly SkiaImageCodec _codec = new();

    [Fact]
    public Task StepForward_PastAnUnreadableFrame_ReachesTheNextOneAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                var good = MakeJpeg(SMALL_EDGE, SMALL_EDGE);
                using var player = OpenPlayer(SMALL_EDGE, SMALL_EDGE, good, "not a jpeg"u8.ToArray(), good);
                await WaitUntilAsync(() => player.CurrentFrame != null);
                var first = player.CurrentFrame;

                // The second press lands while the damaged frame is still being read; both used
                // to count from the frame on screen, so neither could get past the damaged one.
                player.StepForwardCommand.Execute(null);
                player.StepForwardCommand.Execute(null);
                await WaitUntilAsync(() => !ReferenceEquals(player.CurrentFrame, first));

                Assert.Equal(2 * FRAME_SPACING_MS, player.PositionMs);
                Assert.NotSame(first, player.CurrentFrame);

                // Now known to be damaged, it is stepped over rather than landed on.
                player.StepBackCommand.Execute(null);

                Assert.Equal(0, player.PositionMs);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task StepForward_WhenTwoFramesOverflowTheCache_ShowsALiveBitmapAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                // Two of these are just over the cache's byte cap, so adding the second forces an eviction.
                var edge = (int)Math.Sqrt(AppConstants.DECODED_FRAME_CACHE_BYTES / 2 / CapturedFrame.BYTES_PER_PIXEL) + 1;
                var large = MakeJpeg(edge, edge);
                using var player = OpenPlayer(edge, edge, large, large);
                await WaitUntilAsync(() => player.CurrentFrame != null);
                var first = player.CurrentFrame;

                player.StepForwardCommand.Execute(null);
                await WaitUntilAsync(() => !ReferenceEquals(player.CurrentFrame, first));

                var shown = Assert.IsType<WriteableBitmap>(player.CurrentFrame);
                Assert.NotSame(first, shown);

                // A disposed bitmap refuses to lock, and an Image bound to one crashes on its next render.
                using var locked = shown.Lock();
                Assert.Equal(edge, locked.Size.Width);
                return true;
            },
            CancellationToken.None);

    private RecordingPlayerViewModel OpenPlayer(int width, int height, params byte[][] payloads)
    {
        MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, width, height, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < payloads.Length; index++)
            {
                writer.WriteFrame(index * FRAME_SPACING_MS, payloads[index]);
            }

            writer.Complete(payloads.Length * FRAME_SPACING_MS);
        }

        stream.Position = 0;
        return new RecordingPlayerViewModel(RecordingReader.Open(stream, leaveOpen: false), _codec, NullLogSink.Instance);
    }

    private byte[] MakeJpeg(int width, int height) =>
        _codec.EncodeJpeg(new byte[width * height * 4], width, height, width * 4, quality: 80, maxLongEdge: 0);

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < WAIT_ATTEMPTS && !condition(); attempt++)
        {
            await Task.Delay(WAIT_STEP_MS);
        }
    }
}
