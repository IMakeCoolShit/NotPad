using System.Runtime.CompilerServices;
using Avalonia.Headless;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The thumbnails along the editor's timeline: a grid that halves as it zooms, fetched in the background in runs around the middle,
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
    public Task Want_FetchesTheCellsAsOneRunAndDrawsEachAsItArrivesAsync() => RunAsync(async (strip, frames) =>
    {
        var changes = 0;
        strip.Changed += (_, _) => changes++;

        strip.Want([800, 0, 1_600]);
        await TestWait.UntilAsync(() => strip.Count == 3);

        Assert.Equal([(0L, 800L, 3)], frames.Runs);
        Assert.Equal([0, 800, 1_600], frames.Requests);
        Assert.Equal(3, changes);
        Assert.NotNull(strip.Find(800, 800));
        Assert.Equal(16d / 9d, strip.AspectRatio, 6);
        Assert.All(frames.Heights, height => Assert.Equal(EditorFilmstrip.THUMBNAIL_HEIGHT, height));
    });

    [Fact]
    public Task Want_OnlyTheMissingNeighboursOfTheMostWantedJoinItsRunAsync() => RunAsync(async (strip, frames) =>
    {
        strip.Want([300]);
        await TestWait.UntilAsync(() => strip.Count == 1 && !strip.IsBusy);

        // 300 is held, so the middle's run is 400 and 500; 100 and 200 are a run of their own.
        strip.Want([400, 300, 500, 200, 100]);
        await TestWait.UntilAsync(() => strip.Count == 5 && !strip.IsBusy);

        Assert.Equal([(300L, 100L, 1), (400L, 100L, 2), (100L, 100L, 2)], frames.Runs);
    });

    [Fact]
    public Task ARunEndingShort_FetchesTheRestOneAtATimeAsync() => RunAsync(async (strip, frames) =>
    {
        frames.RunLimit = 1;

        strip.Want([100, 0, 200]);
        await TestWait.UntilAsync(() => strip.Count == 3 && !strip.IsBusy);

        Assert.Equal((0L, 100L, 3), frames.Runs[0]);
        Assert.Equal(3, frames.Runs.Count);
        Assert.All(frames.Runs.Skip(1), run => Assert.Equal(1, run.Count));
    });

    [Fact]
    public Task Playing_StopsARunUnderWay_ThenFetchesItAgainAsync() => RunAsync(async (strip, frames) =>
    {
        frames.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        strip.Want([0, 100, 200]);
        await TestWait.UntilAsync(() => frames.Runs.Count == 1);

        strip.IsPaused = true;
        await TestWait.UntilAsync(() => frames.Cancelled == 1 && !strip.IsBusy, "the run to stop");
        Assert.Equal(0, strip.Count);

        frames.Hold.SetResult();
        strip.IsPaused = false;
        await TestWait.UntilAsync(() => strip.Count == 3);
        Assert.Equal(2, frames.Runs.Count);
    });

    [Fact]
    public Task MovingAway_StopsARunNoLongerWanted_ButNotOneStillOnScreenAsync() => RunAsync(async (strip, frames) =>
    {
        frames.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        strip.Want([0, 100]);
        await TestWait.UntilAsync(() => frames.Runs.Count == 1);

        strip.Want([100, 200]);
        await Task.Delay(50);
        Assert.Equal(0, frames.Cancelled);

        strip.Want([5_000, 5_100]);
        await TestWait.UntilAsync(() => frames.Cancelled == 1, "the run to stop");

        frames.Hold.SetResult();
        await TestWait.UntilAsync(() => strip.Count == 2 && !strip.IsBusy);
        Assert.NotNull(strip.Find(5_000, 100));
        Assert.NotNull(strip.Find(5_100, 100));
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

    [Fact]
    public Task KeyframeRun_APictureRepeatingTheOneBefore_IsFetchedAgainAtItsMomentAsync() => RunAsync(async (strip, frames) =>
    {
        frames.ExactJpeg = frames.OtherJpeg;

        strip.Want([0, 2_000, 4_000, 6_000]);
        await TestWait.UntilAsync(() => strip.Count == 4 && !strip.IsBusy);

        // The run's pictures all repeat the first; each after it is fetched again on its own.
        Assert.Equal([(0L, 2_000L, 4), (2_000L, 2_000L, 1), (4_000L, 2_000L, 1), (6_000L, 2_000L, 1)], frames.Runs);
    });

    [Fact]
    public Task KeyframeRun_RepeatsThatComeBackTheSame_StopBeingFetchedAgainAsync() => RunAsync(async (strip, frames) =>
    {
        strip.Want([0, 2_000, 4_000, 6_000, 8_000]);
        await TestWait.UntilAsync(() => strip.Count == 5 && !strip.IsBusy);

        Assert.Equal(EditorFilmstrip.MAX_USELESS_REFINES, frames.Runs.Count(run => run.Count == 1));
    });

    [Fact]
    public Task CloseRun_RepeatsAreNotFetchedAgainAsync() => RunAsync(async (strip, frames) =>
    {
        strip.Want([0, 100, 200]);
        await TestWait.UntilAsync(() => strip.Count == 3 && !strip.IsBusy);

        Assert.Equal([(0L, 100L, 3)], frames.Runs);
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

        /// <summary>A second picture, unlike the first.</summary>
        public byte[] OtherJpeg { get; } = codec.EncodeJpeg([.. Enumerable.Repeat((byte)0xC0, WIDTH * HEIGHT * 4)], WIDTH, HEIGHT, WIDTH * 4, quality: 80, maxLongEdge: 0);

        /// <summary>When set, what a run of one (an exact seek, as an MP4 grabs it) gives.</summary>
        public byte[]? ExactJpeg { get; set; }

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

        /// <summary>Each run asked for: its first moment, its step and how many.</summary>
        public List<(long First, long Step, int Count)> Runs { get; } = [];

        /// <summary>When set, a run ends after this many pictures, as an MP4's does at a damaged stretch.</summary>
        public int? RunLimit { get; set; }

        /// <summary>When set, a run waits on it before each picture.</summary>
        public TaskCompletionSource? Hold { get; set; }

        /// <summary>How many runs were stopped while waiting.</summary>
        public int Cancelled { get; private set; }

        public async IAsyncEnumerable<byte[]> GetThumbnailsAsync(
            long firstMs, long stepMs, int count, int maxHeight, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Runs.Add((firstMs, stepMs, count));
            for (var index = 0; index < Math.Min(count, RunLimit ?? count); index++)
            {
                if (Hold != null)
                {
                    try
                    {
                        await Hold.Task.WaitAsync(cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        Cancelled++;
                        throw;
                    }
                }

                // A run of one is an exact seek, as an MP4's is; a longer run shows the keyframes'.
                yield return await Grab(firstMs + (index * stepMs), maxHeight, count == 1 ? ExactJpeg ?? _jpeg : _jpeg);
            }
        }

        public Task<byte[]> GetThumbnailAsync(long positionMs, int maxHeight, CancellationToken cancellationToken) =>
            Grab(positionMs, maxHeight, _jpeg);

        private Task<byte[]> Grab(long positionMs, int maxHeight, byte[] picture)
        {
            Requests.Add(positionMs);
            Heights.Add(maxHeight);
            return positionMs == FailAt
                ? Task.FromException<byte[]>(new RecordingEditException("No picture here."))
                : Task.FromResult(picture);
        }

        public void Dispose()
        {
        }
    }
}
