using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading.Channels;
using NotPad.Core.Capture;
using NotPad.Core.Imaging;
using NotPad.Core.Storage;

namespace NotPad.Core.Recording;

/// <summary>A live screen recording: two worker threads, a bounded channel and a staging file.</summary>
/// <remarks>
/// <para>
/// <b>Nothing large ever crosses to the UI thread.</b> The capture thread grabs pooled frames,
/// the encoder thread turns them into JPEGs and appends them, and the UI polls
/// <see cref="ReadStats"/> for six numbers on a 250 ms timer. No frame, bitmap or buffer is ever
/// handed to the dispatcher, which is what keeps the editor responsive while recording.
/// </para>
/// <para>
/// <b>Duplicate frames are elided by CRC and never encoded.</b> During bug triage the screen is
/// static most of the time, so this removes 60-90% of frames and skips the JPEG encode — the
/// expensive part — for all of them. It makes timestamps non-uniform, which is correct anyway:
/// capture jitter meant uniform frame rate was always a fiction, and the player is
/// timestamp-driven for exactly this reason.
/// </para>
/// <para>
/// <b>The channel is bounded at four with <c>FullMode.Wait</c> and written with
/// <c>TryWrite</c>.</b> That combination is deliberate and <c>DropWrite</c> would be a bug:
/// <c>DropWrite</c> returns true and silently discards the item, leaking its pooled 8 MB buffer.
/// With <c>Wait</c>, a full channel makes <c>TryWrite</c> return false, the capture thread
/// disposes the frame itself, and the pool stays balanced.
/// </para>
/// <para>
/// <b>The clock starts at the first frame, not at the button press.</b> On Wayland the first
/// capture is what opens the screen cast, and the desktop may put a permission dialog in front of
/// the user before it returns. Timing from before that would write however long they spent reading
/// it into the recording as a stretch where nothing happens, and lengthen the player's scrubber by
/// the same amount — the player is timestamp-driven, so the gap is real. Everything after the
/// first frame is rebased by that offset, including the duration written into the trailer and the
/// elapsed time the status strip shows.
/// </para>
/// <para>
/// <b><c>_lastCrc</c> is deliberately not updated on a drop.</b> If it were, a screen change that
/// arrived while the encoder was busy would be remembered as "already seen" and never recorded
/// at all. Leaving it alone means the next capture of that same content is written. A drop costs
/// a little timing accuracy; a wrong elision loses the bug.
/// </para>
/// </remarks>
internal sealed class RecordingSession : IRecordingSession
{
    private const int CHANNEL_CAPACITY = 4;
    private const string CAPTURE_THREAD_NAME = "nxrec-capture";

    private readonly IScreenCaptureFactory _captureFactory;
    private readonly IImageCodec _codec;
    private readonly IStagingWrite _staging;
    private readonly RecordingWriter _writer;
    private readonly RecordingOptions _options;
    private readonly CaptureRegion _region;
    private readonly ILogSink _log;

    private readonly Channel<CapturedFrameItem> _channel = Channel.CreateBounded<CapturedFrameItem>(
        new BoundedChannelOptions(CHANNEL_CAPACITY)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });

    private readonly CancellationTokenSource _cancellation = new();
    private readonly Stopwatch _stopwatch = Stopwatch.StartNew();
    private readonly TaskCompletionSource _captureThreadFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _stopGate = new();

    private Task? _encoderTask;
    private Task<RecordingResult>? _stopTask;

    /// <summary>
    /// Milliseconds between the user pressing record and the screen first becoming readable.
    /// </summary>
    /// <remarks>
    /// Subtracted from every timestamp and from the reported duration, so the recording starts at
    /// its first frame rather than at the button press. See <see cref="CaptureLoop"/>.
    /// </remarks>
    private long _captureStartOffsetMs;

    private long _framesCaptured;
    private long _framesWritten;
    private long _framesDropped;
    private long _framesElided;
    private long _framesFailed;
    private long _bytesWritten;
    private long _stoppedByCap;
    private long _durationMs;

    private string? _failureMessage;
    private bool _disposed;

    private RecordingSession(
        IScreenCaptureFactory captureFactory,
        IImageCodec codec,
        IStagingWrite staging,
        RecordingWriter writer,
        RecordingOptions options,
        CaptureRegion region,
        ILogSink log)
    {
        _captureFactory = captureFactory;
        _codec = codec;
        _staging = staging;
        _writer = writer;
        _options = options;
        _region = region;
        _log = log;
    }

    /// <summary>Raised on a worker thread when recording fails. Marshal before touching any UI.</summary>
    public event EventHandler<string>? Failed;

    public bool IsRunning => !_cancellation.IsCancellationRequested && !_captureThreadFinished.Task.IsCompleted;

    /// <summary>Declared frame width, after the long-edge downscale.</summary>
    public int Width { get; private init; }

    /// <summary>Declared frame height, after the long-edge downscale.</summary>
    public int Height { get; private init; }

    /// <summary>
    /// Creates the header, starts both workers and returns immediately.
    /// </summary>
    /// <remarks>
    /// <paramref name="region"/> is resolved by the caller, on a worker thread, before this is
    /// called. Resolving it in here would mean opening a native capture handle on whichever
    /// thread happened to call Start and then using it from another, which is exactly what the
    /// thread-affinity rule forbids.
    /// </remarks>
    internal static RecordingSession Start(
        IScreenCaptureFactory captureFactory,
        IImageCodec codec,
        IStagingWrite staging,
        RecordingOptions options,
        CaptureRegion region,
        ILogSink log)
    {
        if (region.IsEmpty)
        {
            throw new ArgumentException($"Cannot record an empty region: {region.Width}x{region.Height}.", nameof(region));
        }

        var (width, height) = codec.GetEncodedSize(region.Width, region.Height, options.MaxLongEdge);
        var writer = RecordingWriter.Create(staging.Stream, width, height, options.Codec, DateTime.UtcNow, leaveOpen: true);

        RecordingSession session = new(captureFactory, codec, staging, writer, options, region, log)
        {
            Width = width,
            Height = height
        };

        session.StartWorkers();
        return session;
    }

    /// <summary>A consistent snapshot of the counters. Safe from any thread.</summary>
    public RecordingStats ReadStats() => new(
        ElapsedSinceFirstFrameMs(),
        Interlocked.Read(ref _framesCaptured),
        Interlocked.Read(ref _framesWritten),
        Interlocked.Read(ref _framesDropped),
        Interlocked.Read(ref _framesElided),
        Interlocked.Read(ref _framesFailed),
        Interlocked.Read(ref _bytesWritten));

    /// <summary>
    /// Stops both workers, drains the encoder, writes the trailer and commits the staging file.
    /// Idempotent, and safe to call from the UI thread.
    /// </summary>
    public Task<RecordingResult> StopAsync()
    {
        lock (_stopGate)
        {
            if (_stopTask == null)
            {
                _stopTask = FinishAsync(commit: true);
            }

            return _stopTask;
        }
    }

    /// <summary>Stops everything and deletes the staging file. Used when the user cancels.</summary>
    public async Task AbortAsync()
    {
        Task<RecordingResult> finishTask;

        lock (_stopGate)
        {
            if (_stopTask == null)
            {
                _stopTask = FinishAsync(commit: false);
            }

            finishTask = _stopTask;
        }

        await finishTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // Disposing without an explicit stop means nobody wanted the result, so the staging file
        // goes. A recording the user never asked to keep must not survive as an orphan.
        await AbortAsync();

        _cancellation.Dispose();
    }

    private void StartWorkers()
    {
        Thread captureThread = new(CaptureLoop)
        {
            IsBackground = true,
            Name = CAPTURE_THREAD_NAME
        };

        // LongRunning rather than Task.Run: the encoder is CPU-bound for the whole recording and
        // would otherwise occupy a thread-pool thread for ten minutes.
        _encoderTask = Task.Factory.StartNew(
            EncodeLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning | TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default).Unwrap();

        captureThread.Start();
    }

    private void CaptureLoop()
    {
        var cancellationToken = _cancellation.Token;

        try
        {
            using var capture = _captureFactory.Create(CaptureIntent.Recording);

            if (!capture.IsSupported)
            {
                throw new ScreenCaptureUnsupportedException(
                    capture.UnsupportedReason ?? "Screen capture is not available in this session.");
            }

            var intervalMs = _options.FrameIntervalMs;
            var nextTickMs = 0L;
            var startOffsetMs = 0L;
            var haveFirstFrame = false;
            uint lastCrc = 0;
            var haveLastCrc = false;

            while (!cancellationToken.IsCancellationRequested)
            {
                var nowMs = _stopwatch.ElapsedMilliseconds - startOffsetMs;
                var waitMs = nextTickMs - nowMs;

                if (waitMs > 0)
                {
                    // An interruptible sleep: cancelling wakes this immediately rather than
                    // leaving Stop waiting out the rest of a frame interval.
                    if (cancellationToken.WaitHandle.WaitOne((int)Math.Min(waitMs, int.MaxValue)))
                    {
                        break;
                    }

                    nowMs = _stopwatch.ElapsedMilliseconds - startOffsetMs;
                }

                if (HasReachedACap(nowMs))
                {
                    Interlocked.Exchange(ref _stoppedByCap, 1);
                    _cancellation.Cancel();
                    break;
                }

                var timestampMs = (int)Math.Clamp(nowMs, 0, int.MaxValue);
                var frame = capture.Capture(_region);

                if (!haveFirstFrame)
                {
                    // Whatever that first capture cost — a Wayland permission dialog, a screen cast
                    // handshake, the first allocation of a 4K surface — is setup, not recording.
                    // Rebasing here rather than before the loop means no frame is wasted priming.
                    haveFirstFrame = true;
                    startOffsetMs = _stopwatch.ElapsedMilliseconds;
                    Interlocked.Exchange(ref _captureStartOffsetMs, startOffsetMs);
                }

                Interlocked.Increment(ref _framesCaptured);

                var crc = Crc32.Compute(frame.ReadOnlySpan);

                if (haveLastCrc && crc == lastCrc)
                {
                    frame.Dispose();
                    Interlocked.Increment(ref _framesElided);
                }
                else if (_channel.Writer.TryWrite(new CapturedFrameItem(frame, timestampMs)))
                {
                    lastCrc = crc;
                    haveLastCrc = true;
                }
                else
                {
                    // Backpressure. The frame is disposed here because the channel never took
                    // ownership of it, and lastCrc is deliberately left alone.
                    frame.Dispose();
                    Interlocked.Increment(ref _framesDropped);
                }

                nextTickMs += intervalMs;

                // More than a whole interval behind: reset rather than trying to catch up, so a
                // stall cannot produce a burst of back-to-back captures.
                if (_stopwatch.ElapsedMilliseconds - startOffsetMs - nextTickMs > intervalMs)
                {
                    nextTickMs = _stopwatch.ElapsedMilliseconds - startOffsetMs;
                }
            }
        }
        catch (Exception ex)
        {
            // A worker-thread boundary. An unhandled exception here would tear down the process,
            // taking the user's unsaved notes with it, so it is recorded and reported instead and
            // whatever frames were already written are kept.
            RecordFailure("capture", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _durationMs, ElapsedSinceFirstFrameMs());
            _channel.Writer.TryComplete();
            _captureThreadFinished.TrySetResult();
        }
    }

    private async Task EncodeLoopAsync()
    {
        try
        {
            await foreach (var item in _channel.Reader.ReadAllAsync(CancellationToken.None))
            {
                try
                {
                    // Once the encoder has failed, remaining frames are still drained and
                    // disposed. Breaking out instead would abandon up to four pooled 8 MB
                    // buffers, and the capture thread would then block on a channel nobody reads.
                    if (_failureMessage == null)
                    {
                        EncodeAndWrite(item);
                    }
                    else
                    {
                        Interlocked.Increment(ref _framesFailed);
                    }
                }
                catch (Exception ex)
                {
                    // Counted, not merely logged. The accounting invariant is how a leaked pooled
                    // buffer is detected, and a frame that reached the encoder and threw is in no
                    // other bucket, so leaving it out would break the sum for a benign reason and
                    // make a real leak indistinguishable from a disk filling up.
                    Interlocked.Increment(ref _framesFailed);
                    RecordFailure("encoder", ex);
                }
                finally
                {
                    item.Frame.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            RecordFailure("encoder", ex);
        }
        finally
        {
            // If the enumeration itself threw, up to CHANNEL_CAPACITY frames are still queued and
            // the pool would simply forget their buffers. Draining here makes the balance a
            // structural property rather than a consequence of ReadAllAsync never failing.
            while (_channel.Reader.TryRead(out var stranded))
            {
                Interlocked.Increment(ref _framesFailed);
                stranded.Frame.Dispose();
            }
        }
    }

    private void EncodeAndWrite(CapturedFrameItem item)
    {
        var frame = item.Frame;

        var payload = _options.Codec == RecordingCodec.Png
            ? _codec.EncodePng(frame.ReadOnlySpan, frame.Width, frame.Height, frame.Stride, _options.MaxLongEdge)
            : _codec.EncodeJpeg(frame.ReadOnlySpan, frame.Width, frame.Height, frame.Stride, _options.JpegQuality, _options.MaxLongEdge);

        _writer.WriteFrame(item.TimestampMs, payload);

        Interlocked.Increment(ref _framesWritten);
        Interlocked.Exchange(ref _bytesWritten, _writer.BytesWritten);
    }

    /// <summary>Milliseconds of actual recording, excluding whatever the first frame cost.</summary>
    /// <remarks>
    /// Safe from any thread: the offset is written once by the capture thread with an interlocked
    /// exchange and is zero until the first frame arrives, so a status-strip read during the
    /// Wayland permission dialog reports zero rather than counting the dialog as recorded time.
    /// </remarks>
    private long ElapsedSinceFirstFrameMs() =>
        Math.Max(0, _stopwatch.ElapsedMilliseconds - Interlocked.Read(ref _captureStartOffsetMs));

    private bool HasReachedACap(long elapsedMs) =>
        elapsedMs >= RecordingFormat.MAX_RECORDING_SECONDS * 1000L
        || Interlocked.Read(ref _bytesWritten) >= RecordingFormat.MAX_RECORDING_BYTES;

    private async Task<RecordingResult> FinishAsync(bool commit)
    {
        await _cancellation.CancelAsync();
        await _captureThreadFinished.Task;

        if (_encoderTask != null)
        {
            await _encoderTask;
        }

        var durationMs = (int)Math.Min(Interlocked.Read(ref _durationMs), int.MaxValue);
        var frameCount = _writer.FrameCount;

        // A recording with no frames is a 56-byte header and trailer that no player can show. It
        // used to be committed into attachments/ regardless, where it sat as an orphan until the
        // next startup sweep — the one case in the application that deliberately created one. The
        // caller was discarding it anyway, so the decision belongs here, before the commit.
        var outcome = !commit
            ? RecordingOutcome.Aborted
            : frameCount > 0 ? RecordingOutcome.Committed : RecordingOutcome.DiscardedEmpty;

        var keepFile = outcome == RecordingOutcome.Committed;

        // The trailer is written even when the encoder failed, as long as the recording is being
        // kept: a finalized file with fewer frames than intended is more useful to the user than
        // a file the reader has to guess the length of.
        try
        {
            if (keepFile)
            {
                _writer.Complete(durationMs);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // The disk filled, or the stream is already gone. The frames already flushed are
            // still readable; the reader reports IsTruncated and plays every one of them.
            RecordFailure("trailer", ex);
        }

        _writer.Dispose();

        long byteSize;

        if (keepFile)
        {
            byteSize = await _staging.CommitAsync(CancellationToken.None);
        }
        else
        {
            _staging.Abort();
            byteSize = 0;
        }

        await _staging.DisposeAsync();

        _log.Info(
            $"RecordingSession - finished - FileName={_staging.FinalFileName} Frames={frameCount.ToString(CultureInfo.InvariantCulture)} "
            + $"Elided={Interlocked.Read(ref _framesElided).ToString(CultureInfo.InvariantCulture)} "
            + $"Dropped={Interlocked.Read(ref _framesDropped).ToString(CultureInfo.InvariantCulture)} "
            + $"Failed={Interlocked.Read(ref _framesFailed).ToString(CultureInfo.InvariantCulture)} "
            + $"Bytes={byteSize.ToString(CultureInfo.InvariantCulture)} Outcome={outcome}");

        return new RecordingResult(
            _staging.FinalFileName,
            byteSize,
            Width,
            Height,
            frameCount,
            durationMs,
            Interlocked.Read(ref _stoppedByCap) != 0,
            outcome);
    }

    private void RecordFailure(string stage, Exception exception)
    {
        var message = $"The recording stopped because the {stage} failed: {DescribeCause(exception)}";

        // First failure wins. A cascade of follow-on errors must not overwrite the one that
        // actually explains what happened.
        if (Interlocked.CompareExchange(ref _failureMessage, message, null) != null)
        {
            return;
        }

        _log.Error($"RecordingSession - {stage} failed - FileName={_staging.FinalFileName}", exception);
        _cancellation.Cancel();

        try
        {
            Failed?.Invoke(this, message);
        }
        catch (Exception notifyFailure)
        {
            // This runs on the capture thread and on the encoder task, both of which exist to not
            // throw. The one subscriber marshals onto the dispatcher, and posting to a dispatcher
            // that has already shut down throws — which, on a plain Thread, kills the process and
            // skips the finally that completes the channel and releases FinishAsync.
            _log.Error(
                $"RecordingSession - the {stage} failure could not be delivered to its subscriber", notifyFailure);
        }
    }

    /// <summary>
    /// The message that actually names the cause, unwrapping the wrappers that hide it.
    /// </summary>
    /// <remarks>
    /// A missing native imaging library surfaces as "The type initializer for 'SkiaSharp.SKImageInfo'
    /// threw an exception", which tells the user nothing. Its inner exception says
    /// "Unable to load shared library 'libSkiaSharp' ... libfontconfig.so.1: cannot open shared
    /// object file", which is a sentence they can act on. This message reaches a status-bar
    /// warning, so it is worth the two lines.
    /// </remarks>
    private static string DescribeCause(Exception exception)
    {
        var cause = exception;

        while (cause is TypeInitializationException or TargetInvocationException && cause.InnerException != null)
        {
            cause = cause.InnerException;
        }

        return cause.Message;
    }

    /// <summary>One frame in flight. The consumer owns disposing <see cref="Frame"/>.</summary>
    private readonly record struct CapturedFrameItem(CapturedFrame Frame, int TimestampMs);
}
