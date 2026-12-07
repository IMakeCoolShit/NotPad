using Avalonia.Headless;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The thumbnails along the editor's timeline: a grid that halves as it zooms, fetched in the background nearest-first,
/// never while playing, a failed moment not asked for twice, and a missing cell drawn from a coarser one.
/// </summary>
public sealed class EditorFilmstripTests
{
    private const int WIDTH = 64;
    private const int HEIGHT = 36;
    private const long DURATION_MS = 10_000;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Theory]
    [InlineData(1, 100)]
    [InlineData(100, 100)]
    [InlineData(101, 200)]
    [InlineData(750, 800)]
    [InlineData(5_000, 6_400)]
    public void StepFor_IsTheFinestDoublingOfTheBaseThatFitsAThumbnail(double msPerThumbnail, long expected) =>
        Assert.Equal(expected, EditorFilmstrip.StepFor(msPerThumbnail));

    [Fact]
    public Task Want_FetchesWhatIsAskedForInOrderAndDrawsAsItArrivesAsync() => RunAsync(async (strip, frames) =>
    {
        var changes = 0;
        strip.Changed += (_, _) => changes++;

        strip.Want([800, 0, 1_600]);
        await TestWait.UntilAsync(() => strip.Count == 3);

        Assert.Equal([800, 0, 1_600], frames.Requests);
        Assert.Equal(3, changes);
        Assert.NotNull(strip.Find(800, 800));
        Assert.Equal(16d / 9d, strip.AspectRatio, 6);
        Assert.All(frames.Heights, height => Assert.Equal(EditorFilmstrip.THUMBNAIL_HEIGHT, height));
    });

    [Fact]
    public Task Find_ACellNotYetFetched_BorrowsTheCoarserCellCoveringItAsync() => RunAsync(async (strip, _) =>
    {
        strip.Want([1_600]);
        await TestWait.UntilAsync(() => strip.Count == 1);

        // Zoomed in twice: the 400 ms cells from 1600 to 3200 show the 1600 ms cell's picture until their own arrive.
        Assert.Same(strip.Find(1_600, 1_600), strip.Find(2_400, 400));
        Assert.Null(strip.Find(400, 400));
    });

    [Fact]
    public Task Paused_FetchesNothingUntilResumedAsync() => RunAsync(async (strip, frames) =>
    {
        strip.IsPaused = true;
        strip.Want([0, 100]);
        await Task.Delay(100);
        Assert.Empty(frames.Requests);

        strip.IsPaused = false;
        await TestWait.UntilAsync(() => strip.Count == 2);
    });

    [Fact]
    public Task AFailedMoment_IsNotAskedForAgainAsync() => RunAsync(async (strip, frames) =>
    {
        frames.FailAt = 200;

        strip.Want([200, 300]);
        await TestWait.UntilAsync(() => strip.Count == 1 && !strip.IsBusy);
        strip.Want([300, 200, 400]);
        await TestWait.UntilAsync(() => strip.Count == 2 && !strip.IsBusy);

        Assert.Equal(1, frames.Requests.Count(request => request == 200));
        Assert.Null(strip.Find(200, 100));
    });

    [Fact]
    public Task Cache_DropsTheLeastRecentlyWantedBeyondItsCapacityAsync() => RunAsync(async (strip, _) =>
    {
        var keys = Enumerable.Range(0, EditorFilmstrip.CAPACITY + 10).Select(index => (long)index * 10).ToList();

        strip.Want(keys);
        await TestWait.UntilAsync(() => !strip.IsBusy && strip.Count == EditorFilmstrip.CAPACITY);

        Assert.Null(strip.Find(0, 10));
        Assert.NotNull(strip.Find(keys[^1], 10));
    });

    private static Task RunAsync(Func<EditorFilmstrip, FakeFrames, Task> body) =>
        _session.Value.Dispatch(
            async () =>
            {
                using FakeFrames frames = new(new SkiaImageCodec());
                using EditorFilmstrip strip = new(frames, NullLogSink.Instance);
                await body(strip, frames);
                return true;
            },
            CancellationToken.None);

    /// <summary>A 16:9 recording whose every moment is the same small JPEG; records what was asked for, and can fail one.</summary>
    private sealed class FakeFrames(SkiaImageCodec codec) : IVideoFrameSource
    {
        private readonly byte[] _jpeg = codec.EncodeJpeg(new byte[WIDTH * HEIGHT * 4], WIDTH, HEIGHT, WIDTH * 4, quality: 80, maxLongEdge: 0);

        public List<long> Requests { get; } = [];

        public List<int> Heights { get; } = [];

        public long? FailAt { get; set; }

        public long DurationMs => DURATION_MS;

        public int Width => 1_920;

        public int Height => 1_080;

        public bool CanPlay => true;

        public long StepMs(long fromMs, int direction) => fromMs;

        public long FrameKeyAt(long positionMs) => positionMs;

        public Task<byte[]> GetFrameAsync(long positionMs, CancellationToken cancellationToken) => Task.FromResult(_jpeg);

        public Task<byte[]> GetThumbnailAsync(long positionMs, int maxHeight, CancellationToken cancellationToken)
        {
            Requests.Add(positionMs);
            Heights.Add(maxHeight);
            return positionMs == FailAt
                ? Task.FromException<byte[]>(new RecordingEditException("No picture here."))
                : Task.FromResult(_jpeg);
        }

        public void Dispose()
        {
        }
    }
}
