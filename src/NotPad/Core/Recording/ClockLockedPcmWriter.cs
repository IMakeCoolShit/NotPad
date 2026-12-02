using System.Collections.Concurrent;

namespace NotPad.Core.Recording;

/// <summary>
/// Feeds raw f32le PCM to a sink at exactly wall-clock rate: real samples when the device delivers
/// them, zeros when it does not, and never more than a few milliseconds ahead.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a clock and not a padder.</b> WASAPI loopback delivers nothing while nothing plays. The
/// old writer padded 20 ms of zeros after 250 ms of quiet, which fed ffmpeg about 7% of real time.
/// ffmpeg interleaves its inputs by timestamp, so the audio input, starving, held the muxer back,
/// the screen grabber's queue filled, and the video was throttled to the audio's pace: the
/// recording "got stuck" and a minute on the timer saved as a few seconds. Reproduced with no
/// grabber at all (<c>lavfi testsrc2 -re</c> + a padded pipe: a 6 s file took 28.8 s). Padding
/// after quiet was rejected because no quiet threshold is both short enough to keep the rate and
/// long enough not to slice silence between late real buffers; a target computed from the clock
/// needs no threshold to tune.
/// </para>
/// <para>
/// Each <see cref="Pump"/> computes how many frames should exist by now, writes the queued real
/// audio up to <see cref="MAX_LEAD_MS"/> ahead of that (trimming any excess sample-accurately), and
/// if the stream is still more than <see cref="FILL_THRESHOLD_MS"/> behind fills zeros to
/// <see cref="FILL_TARGET_LAG_MS"/> behind. Device-clock drift therefore shows up as an occasional
/// trim or a few ms of fill, never as accumulating lag. Adaptive resampling was rejected: a few
/// ms every few minutes is inaudible in a screen recording and resampling is a second source of bugs.
/// </para>
/// <para>
/// One dedicated thread owns the sink. A blocking write (ffmpeg not reading) blocks only that
/// thread, and when it unblocks the next fill writes the whole deficit, so the audio timeline
/// stays locked to wall time. When the thread ends for any reason it disposes the sink, so ffmpeg
/// reads EOF and finishes the audio stream instead of waiting in <c>ReadFile</c> for ever.
/// </para>
/// </remarks>
internal sealed class ClockLockedPcmWriter : IDisposable
{
    /// <summary>Wake-up period of the writer thread; also the granularity of silence fill.</summary>
    private const int WAKE_MS = 10;

    /// <summary>
    /// Behind the clock by more than this, zeros are written. Three 20 ms capture buffers, so real
    /// data that is merely late is not pre-empted by silence and then dropped as "ahead".
    /// </summary>
    private const int FILL_THRESHOLD_MS = 60;

    /// <summary>Fill lands the stream this far behind the clock, leaving room for the next real buffer.</summary>
    private const int FILL_TARGET_LAG_MS = 20;

    /// <summary>Ahead of the clock by more than this, real samples are trimmed, frame-accurately.</summary>
    private const int MAX_LEAD_MS = 40;

    /// <summary>Two seconds queued means ffmpeg is not reading; older audio is dropped and counted.</summary>
    private const int QUEUE_BOUND_MS = 2_000;
    private const int SILENCE_BLOCK_MS = 100;
    private const int JOIN_TIMEOUT_MS = 2_000;
    private const int MILLISECONDS_PER_SECOND = 1_000;

    private readonly Stream _sink;
    private readonly TimeProvider _time;
    private readonly ILogSink _log;
    private readonly string _name;
    private readonly int _sampleRate;
    private readonly int _bytesPerFrame;
    private readonly long _maxLeadFrames;
    private readonly long _fillThresholdFrames;
    private readonly long _fillTargetLagFrames;
    private readonly long _queueBoundBytes;
    private readonly byte[] _silence;
    private readonly ConcurrentQueue<byte[]> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Thread _thread;

    private long _origin = -1;
    private long _written;
    private long _queuedBytes;
    private long _realFrames;
    private long _silenceFrames;
    private long _trimmedFrames;
    private long _droppedFrames;
    private long _maxLagMs;
    private int _sinkDisposed;
    private int _disposed;
    private volatile bool _exited;

    public ClockLockedPcmWriter(Stream sink, int sampleRate, int channels, TimeProvider time, ILogSink log, string name)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);

        _sink = sink;
        _time = time;
        _log = log;
        _name = name;
        _sampleRate = sampleRate;
        _bytesPerFrame = channels * sizeof(float);
        _maxLeadFrames = FramesFor(MAX_LEAD_MS);
        _fillThresholdFrames = FramesFor(FILL_THRESHOLD_MS);
        _fillTargetLagFrames = FramesFor(FILL_TARGET_LAG_MS);
        _queueBoundBytes = FramesFor(QUEUE_BOUND_MS) * _bytesPerFrame;
        _silence = new byte[FramesFor(SILENCE_BLOCK_MS) * _bytesPerFrame];
        _thread = new Thread(Run) { IsBackground = true, Name = "NotPad PCM writer (" + name + ")" };
    }

    public PcmWriterStats Stats => new(
        Interlocked.Read(ref _realFrames),
        Interlocked.Read(ref _silenceFrames),
        Interlocked.Read(ref _trimmedFrames),
        Interlocked.Read(ref _droppedFrames),
        Interlocked.Read(ref _maxLagMs),
        _sampleRate);

    /// <summary>True once the writer thread has ended, for whatever reason; the sink is closed by then.</summary>
    public bool HasExited => _exited;

    /// <summary>Records the clock origin and starts the writer thread.</summary>
    public void Start()
    {
        StartClock();
        _thread.Start();
    }

    /// <summary>The origin alone, for tests that drive <see cref="Pump"/> themselves.</summary>
    internal void StartClock() => Interlocked.CompareExchange(ref _origin, _time.GetTimestamp(), -1);

    /// <summary>Called from the capture callback: copies, never blocks, drops the oldest audio when ffmpeg stops reading.</summary>
    public void Enqueue(ReadOnlySpan<byte> pcm)
    {
        if (_exited || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var whole = pcm.Length - (pcm.Length % _bytesPerFrame);
        if (whole != pcm.Length)
        {
            Interlocked.Increment(ref _trimmedFrames);
        }

        if (whole == 0)
        {
            return;
        }

        _queue.Enqueue(pcm[..whole].ToArray());
        Interlocked.Add(ref _queuedBytes, whole);

        while (Interlocked.Read(ref _queuedBytes) > _queueBoundBytes && _queue.TryDequeue(out var oldest))
        {
            Interlocked.Add(ref _queuedBytes, -oldest.Length);
            Interlocked.Add(ref _droppedFrames, oldest.Length / _bytesPerFrame);
        }

        _wake.Set();
    }

    /// <summary>One iteration: real audio up to the lead limit, then silence if still behind. Only one thread may call it.</summary>
    internal void Pump()
    {
        var origin = Interlocked.Read(ref _origin);
        if (origin < 0)
        {
            return;
        }

        var target = TargetFrames(_time.GetTimestamp() - origin);

        while (_queue.TryDequeue(out var chunk))
        {
            Interlocked.Add(ref _queuedBytes, -chunk.Length);
            long frames = chunk.Length / _bytesPerFrame;
            var allowed = target + _maxLeadFrames - _written;
            if (allowed <= 0)
            {
                Interlocked.Add(ref _trimmedFrames, frames);
                continue;
            }

            var toWrite = Math.Min(frames, allowed);
            _sink.Write(chunk, 0, (int)(toWrite * _bytesPerFrame));
            _written += toWrite;
            Interlocked.Add(ref _realFrames, toWrite);
            if (toWrite < frames)
            {
                Interlocked.Add(ref _trimmedFrames, frames - toWrite);
            }
        }

        var lag = target - _written;
        var lagMs = lag * MILLISECONDS_PER_SECOND / _sampleRate;
        if (lagMs > Interlocked.Read(ref _maxLagMs))
        {
            Interlocked.Exchange(ref _maxLagMs, lagMs);
        }

        if (lag <= _fillThresholdFrames)
        {
            return;
        }

        var fill = lag - _fillTargetLagFrames;
        var blockFrames = _silence.Length / _bytesPerFrame;
        while (fill > 0 && !_shutdown.IsCancellationRequested)
        {
            var slice = Math.Min(fill, blockFrames);
            _sink.Write(_silence, 0, (int)(slice * _bytesPerFrame));
            _written += slice;
            fill -= slice;
            Interlocked.Add(ref _silenceFrames, slice);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _shutdown.Cancel();
        _wake.Set();

        // Disposing the sink first is what releases a writer blocked in Write on a pipe ffmpeg
        // stopped reading; the thread then sees the exception and ends.
        DisposeSink();
        if (_thread.IsAlive && !_thread.Join(JOIN_TIMEOUT_MS))
        {
            _log.Warn($"ClockLockedPcmWriter - writer thread did not end in time. Name={_name}");
            return;
        }

        _wake.Dispose();
        _shutdown.Dispose();
    }

    private void Run()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                _wake.WaitOne(WAKE_MS);
                Pump();
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // ffmpeg closed its end, or the session is stopping. Either way this thread is done.
        }
        catch (Exception exception)
        {
            // Last-resort boundary of a dedicated thread: an escape here would end the process.
            _log.Error($"ClockLockedPcmWriter - writer failed; the audio track ends here. Name={_name}", exception);
        }
        finally
        {
            _exited = true;
            DisposeSink();
        }
    }

    private void DisposeSink()
    {
        if (Interlocked.Exchange(ref _sinkDisposed, 1) != 0)
        {
            return;
        }

        try
        {
            _sink.Dispose();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // A pipe whose reader already left fails its final flush; there is nothing left to deliver.
        }
    }

    private long FramesFor(int milliseconds) => (long)_sampleRate * milliseconds / MILLISECONDS_PER_SECOND;

    /// <summary>Frames that should exist after <paramref name="elapsedTicks"/>, split so the multiply cannot overflow.</summary>
    private long TargetFrames(long elapsedTicks)
    {
        var frequency = _time.TimestampFrequency;
        return (elapsedTicks / frequency * _sampleRate) + (elapsedTicks % frequency * _sampleRate / frequency);
    }
}
