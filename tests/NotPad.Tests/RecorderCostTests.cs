using System.Buffers;
using System.Diagnostics;
using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Storage;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// What recording costs the rest of the app: the collector's time, and the UI thread's. A recording at 30 fps must not
/// make the collector run gen-2 passes all the way through it, nor make drawing the window much slower than it is idle.
/// </summary>
/// <remarks>
/// Its own collection, run with nothing else alongside, because collections are counted process-wide and another
/// test's allocations would land in this one's count.
/// </remarks>
[Collection(RecorderCostCollection.NAME)]
public sealed class RecorderCostTests
{
    private const int WIDTH = 1920;
    private const int HEIGHT = 1080;
    private const int STRIDE = WIDTH * CapturedFrame.BYTES_PER_PIXEL;
    private const int RECORD_MS = 3000;
    private const int ENCODES = 10;
    private const int BLOCK = 4;

    /// <summary>The channel's four, one being captured and one being encoded.</summary>
    private const int POOLED_FRAMES = 6;

    /// <summary>Arrays this size or larger go on the large object heap, which only a gen-2 collection tidies.</summary>
    private const int LARGE_OBJECT_BYTES = 85_000;

    /// <summary>A few small Skia handles per frame are fine; a frame's encoded bytes are not.</summary>
    private const long MAX_MANAGED_BYTES_PER_FRAME = 8 * 1024;

    private const int MAX_GEN2_IN_A_RECORDING = 2;

    private static readonly CaptureRegion _region = new(0, 0, WIDTH, HEIGHT);

    [Fact]
    public void EncodingIntoTheRecordersBuffer_AllocatesNoPayloadPerFrame_AndWritesTheSameBytes()
    {
        SkiaImageCodec codec = new();
        var pixels = BusyScreen(seed: 1);
        ArrayBufferWriter<byte> payload = new();
        codec.EncodeJpeg(pixels, WIDTH, HEIGHT, STRIDE, RecordingFormat.DEFAULT_JPEG_QUALITY, RecordingFormat.MAX_FRAME_LONG_EDGE, payload);

        // A busy screen's frame is past the large-object threshold, which is what made a new array per frame costly.
        Assert.True(payload.WrittenCount > LARGE_OBJECT_BYTES, $"The test screen encoded to only {payload.WrittenCount} bytes.");
        Assert.Equal(
            codec.EncodeJpeg(pixels, WIDTH, HEIGHT, STRIDE, RecordingFormat.DEFAULT_JPEG_QUALITY, RecordingFormat.MAX_FRAME_LONG_EDGE),
            payload.WrittenSpan.ToArray());

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var frame = 0; frame < ENCODES; frame++)
        {
            payload.ResetWrittenCount();
            codec.EncodeJpeg(pixels, WIDTH, HEIGHT, STRIDE, RecordingFormat.DEFAULT_JPEG_QUALITY, RecordingFormat.MAX_FRAME_LONG_EDGE, payload);
        }

        var perFrame = (GC.GetAllocatedBytesForCurrentThread() - before) / ENCODES;
        Assert.True(perFrame < MAX_MANAGED_BYTES_PER_FRAME, $"Each encode allocated {perFrame} managed bytes.");
    }

    [Fact]
    public async Task ThreeSecondsOfABusyScreen_RunFewGen2CollectionsAsync()
    {
        BusyScreenFactory screen = new([BusyScreen(seed: 2), BusyScreen(seed: 3), BusyScreen(seed: 4)]);
        CountingStagingWrite staging = new();
        RecordingOptions options = new() { FramesPerSecond = RecordingFormat.MAX_FPS };

        // The frame pool's first rents are new arrays by design, and the test's own screens are large: both before the count.
        WarmTheFramePool();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var gen2Before = GC.CollectionCount(2);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var session = RecordingSession.Start(screen, new SkiaImageCodec(), staging, options, _region, NullLogSink.Instance);
        await Task.Delay(RECORD_MS);
        var result = await session.StopAsync();
        var perFrame = (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore) / Math.Max(1, result.FrameCount);
        var gen2 = GC.CollectionCount(2) - gen2Before;
        await session.DisposeAsync();

        Assert.True(result.FrameCount >= 10, $"Only {result.FrameCount} frames were written.");
        var averageFrame = staging.Length / result.FrameCount;
        Assert.True(averageFrame > LARGE_OBJECT_BYTES, $"Frames averaged {averageFrame} bytes, too small to stand for a busy screen.");

        // Under half a frame's bytes: the encoded frame itself never becomes a managed array (it did, one per frame).
        Assert.True(perFrame < averageFrame / 2, $"Recording allocated {perFrame} managed bytes per {averageFrame}-byte frame.");
        Assert.True(gen2 <= MAX_GEN2_IN_A_RECORDING, $"{gen2} gen-2 collections ran during {result.FrameCount} frames.");
    }

    [Fact]
    public Task DrawingTheWindowWhileItRecords_CostsAboutWhatItDoesIdleAsync() =>
        HeadlessShell.RunAsync(
            async (window, viewModel, services) =>
            {
                window.Width = WIDTH;
                window.Height = HEIGHT;
                await HeadlessShell.PumpAsync(200);

                var factory = (AppWindowCaptureFactory)((IMainWindowView)window).CreateAppWindowCapture();
                using AppWindowFrameRenderer renderer = new(() => window, factory.FrameSize);
                using CapturedFrame frame = new(factory.FrameSize.Width, factory.FrameSize.Height, factory.FrameSize.Width * CapturedFrame.BYTES_PER_PIXEL);

                async Task<double> GrabAsync(int milliseconds)
                {
                    var grabs = 0;
                    var clock = Stopwatch.StartNew();
                    Stopwatch grab = new();
                    while (clock.ElapsedMilliseconds < milliseconds)
                    {
                        grab.Start();
                        renderer.RenderInto(frame);
                        grab.Stop();
                        grabs++;
                        await HeadlessShell.PumpAsync(30);
                    }

                    return grab.Elapsed.TotalMilliseconds / grabs;
                }

                await GrabAsync(300);
                var idle = await GrabAsync(1000);

                var gen2Before = GC.CollectionCount(2);
                var session = await services.Capture.StartAppWindowRecordingAsync(
                    viewModel.SelectedTab!.Id, new RecordingOptions { FramesPerSecond = RecordingFormat.MAX_FPS }, delaySeconds: 0, factory);
                var recording = await GrabAsync(RECORD_MS);
                var result = await session.StopAsync();
                var gen2 = GC.CollectionCount(2) - gen2Before;
                await session.DisposeAsync();

                Assert.True(result.IsCommitted);
                Assert.True(recording <= (idle * 2) + 10, $"A grab took {recording:0.0} ms while recording, {idle:0.0} ms idle.");
                Assert.True(gen2 <= MAX_GEN2_IN_A_RECORDING, $"{gen2} gen-2 collections ran during the recording.");
            });

    /// <summary>Fills the shared pool with as many frame buffers as a recording holds at once, as a long recording's pool is.</summary>
    private static void WarmTheFramePool()
    {
        List<CapturedFrame> frames = [];
        for (var index = 0; index < POOLED_FRAMES; index++)
        {
            frames.Add(new CapturedFrame(WIDTH, HEIGHT, STRIDE));
        }

        frames.ForEach(frame => frame.Dispose());
    }

    /// <summary>Blocks of colour, like a screen full of pictures and text: hard to compress, as real screens can be.</summary>
    private static byte[] BusyScreen(int seed)
    {
        Random random = new(seed);
        var pixels = new byte[STRIDE * HEIGHT];
        Span<byte> colour = stackalloc byte[3];
        for (var y = 0; y < HEIGHT; y += BLOCK)
        {
            for (var x = 0; x < WIDTH; x += BLOCK)
            {
                random.NextBytes(colour);
                for (var row = y; row < y + BLOCK; row++)
                {
                    for (var column = x; column < x + BLOCK; column++)
                    {
                        var at = (row * STRIDE) + (column * CapturedFrame.BYTES_PER_PIXEL);
                        pixels[at] = colour[0];
                        pixels[at + 1] = colour[1];
                        pixels[at + 2] = colour[2];
                        pixels[at + 3] = 0xFF;
                    }
                }
            }
        }

        return pixels;
    }

    /// <summary>A screen that changes every capture, cycling through the given pictures.</summary>
    private sealed class BusyScreenFactory(byte[][] screens) : IScreenCaptureFactory, IScreenCapture
    {
        private int _captures;

        public bool IsSupported => true;

        public string? UnsupportedReason => null;

        public bool IsLikelyXWayland => false;

        public IScreenCapture Create(CaptureIntent intent = CaptureIntent.Screenshot) => this;

        public IReadOnlyList<CaptureDisplay> GetDisplays() => [new CaptureDisplay("0", "Busy", _region, true)];

        public CaptureRegion GetVirtualScreenBounds() => _region;

        public CapturedFrame Capture(CaptureRegion region)
        {
            CapturedFrame frame = new(WIDTH, HEIGHT, STRIDE);
            screens[_captures++ % screens.Length].CopyTo(frame.Span);
            return frame;
        }

        public void Dispose()
        {
            // Nothing is held between captures.
        }
    }

    /// <summary>A staging file that only counts its bytes, as a file on disk costs the heap nothing per frame.</summary>
    /// <remarks>A <see cref="MemoryStream"/> would double onto the large object heap as it grew and be counted against the recorder.</remarks>
    private sealed class CountingStagingWrite : IStagingWrite
    {
        private readonly CountingStream _stream = new();

        public Stream Stream => _stream;

        public string StagingPath => "(counted)";

        public string FinalFileName => "00000000000000000000000000000042.nxrec";

        public long Length => _stream.Length;

        public Task<long> CommitAsync(CancellationToken cancellationToken = default) => Task.FromResult(_stream.Length);

        public void Abort()
        {
            // Nothing on disk to remove.
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingStream : Stream
    {
        private long _length;

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _length;

        public override long Position
        {
            get => _length;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => _length += count;

        public override void Write(ReadOnlySpan<byte> buffer) => _length += buffer.Length;

        public override void Flush()
        {
            // Nothing is buffered.
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>Runs <see cref="RecorderCostTests"/> on its own, so other tests' allocations stay out of its collection counts.</summary>
[CollectionDefinition(NAME, DisableParallelization = true)]
public sealed class RecorderCostCollection
{
    public const string NAME = "RecorderCost";
}
