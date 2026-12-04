using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Storage;
using Xunit;

namespace NotPad.Tests;

/// <summary>End-to-end tests for the two-thread recording engine, against a fake screen.</summary>
/// <remarks>
/// <para>
/// <b>The frame-accounting assertion is the one that matters.</b> Every captured frame must take
/// exactly one of four paths — written, elided, dropped, or failed in the encoder — and each of
/// those paths is responsible for returning an 8 MB pooled buffer. If the four counters ever fail
/// to add up to the capture count, a frame went somewhere unaccounted for, which means a pooled
/// buffer was never returned. That leak is invisible in a short run and exhausts memory during a
/// real ten-minute recording, so it is checked here rather than discovered in the field. The
/// fourth bucket exists because without it an encoder error broke the sum for a benign reason,
/// and a real leak would then have been indistinguishable from a disk filling up.
/// </para>
/// <para>
/// The plan does not list this file, and it is here anyway: <c>RecordingSession</c> is the only
/// component in the core layer with two worker threads, a bounded channel and manual buffer
/// ownership, and leaving the piece most likely to have a concurrency bug covered solely by a
/// manual smoke test would be the wrong trade.
/// </para>
/// <para>
/// Timing assertions are deliberately loose. These run on shared CI hardware where a thread can
/// be descheduled for a hundred milliseconds, and a test that demands an exact frame count would
/// fail for reasons that have nothing to do with the code.
/// </para>
/// <para>
/// <b>The codec is a fake, and that is not laziness.</b> These tests are about the two-thread
/// engine — the channel, the elision, the buffer accounting and the commit decision — and none of
/// them is about JPEG. Injecting the real <c>SkiaImageCodec</c> made every one of them depend on a
/// native imaging stack: on a Debian container without <c>libfontconfig1</c>, the first encode
/// threw a <c>TypeInitializationException</c>, the session cancelled itself, and seven tests
/// failed with "the capture thread produced only 1 frames in ten seconds" — a message pointing at
/// the one component that was working correctly. <c>IImageCodec</c> exists to be substituted;
/// these tests substitute it. The real codec is exercised where it belongs, by the tests that are
/// actually about encoding.
/// </para>
/// </remarks>
public sealed class RecordingSessionTests
{
    private const int FRAME_WIDTH = 32;
    private const int FRAME_HEIGHT = 24;

    private static readonly CaptureRegion _region = new(0, 0, FRAME_WIDTH, FRAME_HEIGHT);
    private static readonly FakeImageCodec _codec = new();

    [Fact]
    public async Task Record_ChangingScreen_ProducesAReadableRecordingAsync()
    {
        FakeCaptureFactory factory = new(captureIndex => (byte)(captureIndex * 7));
        MemoryStagingWrite staging = new("00000000000000000000000000000001.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 4);
        var result = await session.StopAsync();

        Assert.False(session.IsRunning);
        Assert.True(result.FrameCount > 0, "a changing screen must produce frames");
        Assert.Equal(FRAME_WIDTH, result.Width);
        Assert.Equal(FRAME_HEIGHT, result.Height);
        Assert.False(result.StoppedByCap);
        Assert.NotNull(staging.Committed);
        Assert.False(staging.Aborted);

        using MemoryStream stream = new(staging.Committed, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.True(reader.IsFinalized);
        Assert.False(reader.IsTruncated);
        Assert.Equal(result.FrameCount, reader.FrameCount);
        Assert.NotEmpty(reader.ReadFramePayload(0));
    }

    [Fact]
    public async Task Record_SlowFirstFrame_DoesNotPutDeadTimeAtTheStartOfThePlaybackAsync()
    {
        // On Wayland the first capture opens the screen cast, and the desktop may show a
        // permission dialog before it returns. The player is timestamp-driven, so timing from the
        // button press would put however long the user spent reading that dialog at the front of
        // the recording as a stretch where nothing happens, and stretch the scrubber to match.
        const int firstCaptureDelayMs = 600;

        FakeCaptureFactory factory = new(captureIndex => (byte)(captureIndex * 17), firstCaptureDelayMs: firstCaptureDelayMs);
        MemoryStagingWrite staging = new("00000000000000000000000000000021.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 4);
        var result = await session.StopAsync();

        Assert.NotNull(staging.Committed);

        using MemoryStream stream = new(staging.Committed, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.True(reader.FrameCount > 1, "the slow first frame and the ones after it must all be recorded");

        // Loose, because these run on shared hardware. Two things are asserted and both matter:
        // the gap is between the first and second frames, not before the first, so checking only
        // frame zero would pass with the bug present.
        Assert.True(
            reader.Frames[0].TimestampMs < firstCaptureDelayMs / 2,
            $"the first frame is at {reader.Frames[0].TimestampMs} ms, so the setup time was recorded as content");

        Assert.True(
            reader.Frames[1].TimestampMs < firstCaptureDelayMs / 2,
            $"the second frame is at {reader.Frames[1].TimestampMs} ms, so playback would stall on the first frame "
            + $"for most of the {firstCaptureDelayMs} ms of setup");

        Assert.True(
            result.DurationMs < firstCaptureDelayMs,
            $"the recording claims {result.DurationMs} ms, which includes the {firstCaptureDelayMs} ms setup");
    }

    [Fact]
    public async Task ReadStats_BeforeTheFirstFrame_ReportsNoElapsedTimeAsync()
    {
        // The status strip polls during the Wayland permission dialog; that wait is setup, not recording.
        const int firstCaptureDelayMs = 600;

        FakeCaptureFactory factory = new(captureIndex => (byte)(captureIndex * 19), firstCaptureDelayMs: firstCaptureDelayMs);
        MemoryStagingWrite staging = new("00000000000000000000000000000022.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        try
        {
            await WaitForCapturesAsync(factory, minimumCaptures: 1);
            await Task.Delay(firstCaptureDelayMs / 3);

            Assert.Equal(0, session.ReadStats().ElapsedMs);
        }
        finally
        {
            await session.AbortAsync();
        }
    }

    [Fact]
    public async Task Record_AsksTheFactoryForARecordingBackendAsync()
    {
        // Wayland screenshots and Wayland recordings go through two different portals, so a
        // recording that asked for the screenshot backend would take one frame through a portal
        // that writes a PNG to disk per call.
        FakeCaptureFactory factory = new(captureIndex => (byte)captureIndex);
        MemoryStagingWrite staging = new("00000000000000000000000000000022.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 1);
        await session.StopAsync();

        Assert.Equal(CaptureIntent.Recording, factory.LastIntent);
    }

    [Fact]
    public async Task Record_EveryCapturedFrameIsAccountedForOnExactlyOnePathAsync()
    {
        FakeCaptureFactory factory = new(captureIndex => (byte)(captureIndex * 11));
        MemoryStagingWrite staging = new("00000000000000000000000000000002.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 6);
        await session.StopAsync();

        var stats = session.ReadStats();

        Assert.True(
            stats.IsAccountingBalanced,
            $"captured {stats.FramesCaptured} but accounted for "
            + $"{stats.FramesWritten + stats.FramesElided + stats.FramesDropped + stats.FramesFailed}");
    }

    [Fact]
    public async Task Record_EncoderThrows_StillBalancesTheFrameAccountingAsync()
    {
        // The invariant is a leak detector: each path returns one pooled 8 MB buffer, so a frame
        // in no bucket means a buffer went somewhere unaccounted for. Before the failed bucket
        // existed, an encoder error broke the sum for a benign reason and a real leak would have
        // been indistinguishable from a full disk.
        FakeCaptureFactory factory = new(captureIndex => (byte)(captureIndex * 13));
        MemoryStagingWrite staging = new("00000000000000000000000000000011.nxrec");
        FakeImageCodec failing = new(successfulCalls: 0);

        var session = RecordingSession.Start(factory, failing, staging, BuildOptions(), _region, NullLogSink.Instance);

        string? reported = null;
        session.Failed += (_, message) => reported = message;

        await WaitForCapturesAsync(factory, minimumCaptures: 1);
        await session.StopAsync();

        var stats = session.ReadStats();

        Assert.True(stats.FramesFailed > 0, "a frame the encoder threw on is a fourth outcome, not an unexplained gap");
        Assert.True(
            stats.IsAccountingBalanced,
            $"captured {stats.FramesCaptured}, written {stats.FramesWritten}, elided {stats.FramesElided}, "
            + $"dropped {stats.FramesDropped}, failed {stats.FramesFailed}");
        Assert.True(reported == null || reported.Contains("encoder", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StopAsync_NoFramesWereCaptured_DiscardsTheFileRatherThanCommittingAnEmptyOneAsync()
    {
        // The session used to commit a 56-byte header and trailer that no player can show, and
        // the caller then discarded the result and left it in attachments/ as a deliberate orphan
        // until the next startup sweep.
        FakeCaptureFactory factory = new(_ => 0, unsupportedReason: "there is no display here");
        MemoryStagingWrite staging = new("00000000000000000000000000000012.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        var result = await session.StopAsync();

        Assert.Equal(0, result.FrameCount);
        Assert.Equal(RecordingOutcome.DiscardedEmpty, result.Outcome);
        Assert.False(result.IsCommitted);
        Assert.Null(staging.Committed);
        Assert.True(staging.Aborted);
    }

    [Fact]
    public async Task AbortAsync_ThenStopAsync_ReportsTheAbortRatherThanASuccessShapedResultAsync()
    {
        // Stop and abort share one finish task, so whichever arrives first decides. The second
        // caller used to receive the other's answer with no way to tell: a plausible frame count,
        // zero bytes, and a file that had already been deleted.
        FakeCaptureFactory factory = new(captureIndex => (byte)(captureIndex * 3));
        MemoryStagingWrite staging = new("00000000000000000000000000000013.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 2);
        await session.AbortAsync();

        var result = await session.StopAsync();

        Assert.Equal(RecordingOutcome.Aborted, result.Outcome);
        Assert.False(result.IsCommitted);
        Assert.Null(staging.Committed);
    }

    [Fact]
    public async Task Record_MotionlessScreen_ElidesEveryDuplicateFrameAsync()
    {
        // Every capture returns identical pixels, which is what a static screen looks like during
        // real bug triage — and is the case the CRC elision exists for.
        FakeCaptureFactory factory = new(_ => 0x42);
        MemoryStagingWrite staging = new("00000000000000000000000000000003.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 8);
        var result = await session.StopAsync();

        var stats = session.ReadStats();

        Assert.Equal(1, result.FrameCount);
        Assert.True(stats.FramesElided > 0, "identical frames must be skipped without being encoded");
    }

    [Fact]
    public async Task Record_DurationIsWallClock_NotTheLastFrameTimestampAsync()
    {
        FakeCaptureFactory factory = new(_ => 0x11);
        MemoryStagingWrite staging = new("00000000000000000000000000000004.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 6);
        var result = await session.StopAsync();

        using MemoryStream stream = new(staging.Committed!, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(result.DurationMs, reader.DurationMs);
        Assert.True(
            reader.DurationMs >= reader.Frames[^1].TimestampMs,
            "a recording that ends on a motionless screen must still report those seconds");
    }

    [Fact]
    public async Task AbortAsync_DeletesTheStagingFileAndCommitsNothingAsync()
    {
        FakeCaptureFactory factory = new(captureIndex => (byte)captureIndex);
        MemoryStagingWrite staging = new("00000000000000000000000000000005.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 3);
        await session.AbortAsync();

        Assert.True(staging.Aborted);
        Assert.Null(staging.Committed);
        Assert.False(session.IsRunning);
    }

    [Fact]
    public async Task StopAsync_CalledTwice_IsIdempotentAsync()
    {
        FakeCaptureFactory factory = new(captureIndex => (byte)captureIndex);
        MemoryStagingWrite staging = new("00000000000000000000000000000006.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 2);

        var first = await session.StopAsync();
        var second = await session.StopAsync();

        Assert.Same(first, second);
        Assert.Equal(1, staging.CommitCount);
    }

    [Fact]
    public async Task DisposeAsync_WithoutAnExplicitStop_AbortsRatherThanKeepingTheFileAsync()
    {
        FakeCaptureFactory factory = new(captureIndex => (byte)captureIndex);
        MemoryStagingWrite staging = new("00000000000000000000000000000007.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        await WaitForCapturesAsync(factory, minimumCaptures: 2);
        await session.DisposeAsync();
        await session.DisposeAsync();

        Assert.True(staging.Aborted, "a recording nobody asked to keep must not survive as an orphan");
        Assert.Null(staging.Committed);
    }

    [Fact]
    public async Task Record_CaptureUnsupported_RaisesFailedAndStopsCleanlyAsync()
    {
        FakeCaptureFactory factory = new(_ => 0, unsupportedReason: "there is no display here");
        MemoryStagingWrite staging = new("00000000000000000000000000000008.nxrec");

        string? reported = null;

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);
        session.Failed += (_, message) => reported = message;

        var result = await session.StopAsync();

        Assert.Equal(0, result.FrameCount);
        Assert.Equal(RecordingOutcome.DiscardedEmpty, result.Outcome);
        Assert.Null(staging.Committed);

        // The event may be raised before the handler is attached, since the capture thread starts
        // immediately, so the outcome is what is asserted rather than the notification.
        Assert.True(reported == null || reported.Contains("capture", StringComparison.Ordinal));
    }

    [Fact]
    public void Start_EmptyRegion_IsRefused()
    {
        FakeCaptureFactory factory = new(_ => 0);
        MemoryStagingWrite staging = new("00000000000000000000000000000009.nxrec");

        Assert.Throws<ArgumentException>(
            () => RecordingSession.Start(factory, _codec, staging, BuildOptions(), CaptureRegion.Empty, NullLogSink.Instance));
    }

    [Fact]
    public async Task Start_WritesTheHeaderBeforeAnyFrameExistsAsync()
    {
        FakeCaptureFactory factory = new(_ => 0);
        MemoryStagingWrite staging = new("00000000000000000000000000000010.nxrec");

        var session = RecordingSession.Start(factory, _codec, staging, BuildOptions(), _region, NullLogSink.Instance);

        try
        {
            Assert.True(staging.Length >= RecordingFormat.HEADER_LENGTH);
            Assert.Equal(FRAME_WIDTH, session.Width);
            Assert.Equal(FRAME_HEIGHT, session.Height);
        }
        finally
        {
            await session.AbortAsync();
        }
    }

    private static RecordingOptions BuildOptions() => new()
    {
        FramesPerSecond = RecordingFormat.MAX_FPS,
        MaxLongEdge = RecordingFormat.MAX_FRAME_LONG_EDGE
    };

    /// <summary>
    /// Waits until the fake screen has been grabbed enough times, rather than sleeping for a
    /// fixed period. A wall-clock wait would either be slow or flaky depending on the machine.
    /// </summary>
    private static async Task WaitForCapturesAsync(FakeCaptureFactory factory, int minimumCaptures)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (factory.CaptureCount < minimumCaptures && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(
            factory.CaptureCount >= minimumCaptures,
            $"the capture thread produced only {factory.CaptureCount} frames in ten seconds");
    }

    /// <summary>
    /// An encoder that produces a small deterministic payload and never touches a native library.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The payload is derived from the surface so that different frames produce different bytes,
    /// which is what makes a round-trip through the reader meaningful. It is not a real JPEG —
    /// nothing in these tests decodes it — and the frame elision under test keys on the CRC of the
    /// captured pixels rather than of the encoded payload, so a stand-in cannot change the
    /// behaviour being measured.
    /// </para>
    /// <para>
    /// <paramref name="successfulCalls"/> is how many encodes succeed before every later one
    /// throws, which is how the frame-accounting test reproduces a disk filling up mid-recording.
    /// </para>
    /// </remarks>
    private sealed class FakeImageCodec(int successfulCalls = int.MaxValue) : IImageCodec
    {
        private const int PAYLOAD_LENGTH = 16;

        private int _calls;

        public byte[] EncodeJpeg(ReadOnlySpan<byte> bgra, int width, int height, int stride, int quality, int maxLongEdge) =>
            Encode(bgra);

        public byte[] EncodePng(ReadOnlySpan<byte> bgra, int width, int height, int stride, int maxLongEdge) =>
            Encode(bgra);

        public DecodedImage Decode(ReadOnlySpan<byte> encoded) =>
            throw new NotSupportedException("The recording engine never decodes; use the real codec for that.");

        public byte[] MakeThumbnailPng(ReadOnlySpan<byte> encodedSource, int maxEdge) =>
            throw new NotSupportedException("The recording engine never makes thumbnails; use the real codec for that.");

        public (int Width, int Height) GetEncodedSize(int width, int height, int maxLongEdge)
        {
            var longEdge = Math.Max(width, height);

            if (maxLongEdge <= 0 || longEdge <= maxLongEdge)
            {
                return (width, height);
            }

            var scale = (double)maxLongEdge / longEdge;

            return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
        }

        private byte[] Encode(ReadOnlySpan<byte> bgra)
        {
            if (Interlocked.Increment(ref _calls) > successfulCalls)
            {
                throw new IOException("There is not enough space on the disk.");
            }

            var payload = new byte[PAYLOAD_LENGTH];
            payload[0] = (byte)bgra.Length;

            for (var index = 1; index < PAYLOAD_LENGTH; index++)
            {
                payload[index] = bgra[Math.Min(index, bgra.Length - 1)];
            }

            return payload;
        }
    }

    /// <summary>A screen that never changes unless the fill function says so.</summary>
    private sealed class FakeCaptureFactory(
        Func<int, byte> fillForCapture, string? unsupportedReason = null, int firstCaptureDelayMs = 0)
        : IScreenCaptureFactory, IScreenCapture
    {
        private int _captureCount;

        public int CaptureCount => Volatile.Read(ref _captureCount);

        public bool IsSupported => unsupportedReason == null;

        public string? UnsupportedReason => unsupportedReason;

        public bool IsLikelyXWayland => false;

        /// <summary>The intent is recorded rather than acted on: one fake screen serves both.</summary>
        public IScreenCapture Create(CaptureIntent intent = CaptureIntent.Screenshot)
        {
            LastIntent = intent;
            return this;
        }

        public CaptureIntent LastIntent { get; private set; } = CaptureIntent.Screenshot;

        public IReadOnlyList<CaptureDisplay> GetDisplays() => [new CaptureDisplay("0", "Fake", _region, true)];

        public CaptureRegion GetVirtualScreenBounds() => _region;

        public CapturedFrame Capture(CaptureRegion region)
        {
            var index = Interlocked.Increment(ref _captureCount) - 1;

            if (index == 0 && firstCaptureDelayMs > 0)
            {
                // Stands in for a Wayland screen cast handshake and the permission dialog in front
                // of it: the first frame is slow and every one after it is not.
                Thread.Sleep(firstCaptureDelayMs);
            }

            CapturedFrame frame = new(region.Width, region.Height, region.Width * 4);

            try
            {
                frame.Span.Fill(fillForCapture(index));
                return frame;
            }
            catch
            {
                frame.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            // The factory and the capture are the same object here so that the test can read the
            // capture count after the session has disposed its instance.
        }
    }

    /// <summary>An in-memory stand-in for a staging file, so no test touches the disk.</summary>
    private sealed class MemoryStagingWrite(string finalFileName) : IStagingWrite
    {
        private readonly MemoryStream _stream = new();

        public Stream Stream => _stream;

        public string StagingPath => "(memory)";

        public string FinalFileName => finalFileName;

        public byte[]? Committed { get; private set; }

        public bool Aborted { get; private set; }

        public int CommitCount { get; private set; }

        public long Length => _stream.Length;

        public Task<long> CommitAsync(CancellationToken cancellationToken = default)
        {
            CommitCount++;
            Committed = _stream.ToArray();

            return Task.FromResult((long)Committed.Length);
        }

        public void Abort() => Aborted = true;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
