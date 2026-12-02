using System.Diagnostics;
using System.Text;
using NotPad.Core.Capture;
using NotPad.Core.Capture.Windows;
using NotPad.Core.Storage;

namespace NotPad.Core.Recording;

/// <summary>
/// Screen recording by ffmpeg: its own grabber for the platform, the cursor drawn, the
/// microphone if asked, a hardware H.264 encoder when one exists, and a fragmented MP4 that stays
/// playable up to the last fragment if anything dies.
/// </summary>
/// <remarks>
/// <para>
/// Nothing is captured in-process. ffmpeg is started with the region, the frame rate and the
/// output path, runs on its own, and is told to stop by Ctrl+C on its console and a <c>q</c> on
/// its standard input, which is how it finishes the file cleanly.
/// </para>
/// <para>
/// <b>Every decision is made before the process starts, off the UI thread.</b> Probes come from
/// <see cref="FfmpegCapabilities"/> (pre-warmed at startup), the monitor from
/// <see cref="DxgiOutputLocator"/>, and the command line from the pure
/// <see cref="FfmpegArgumentsBuilder"/>. <see cref="StartAsync"/> must be called inside
/// <c>Task.Run</c>: WASAPI initialisation and <c>Process.Start</c> are both blocking.
/// </para>
/// <para>
/// <b>ffmpeg's progress drives everything the user sees.</b> The pill shows wall time since the
/// first media arrived; the saved duration is ffmpeg's <c>out_time</c>; and
/// <see cref="RecordingHealthMonitor"/> compares the two, so a recording that falls behind says
/// so while it runs instead of after it is saved. The ten-minute and 2 GB caps are enforced here
/// too, by a graceful stop, so the file is finished properly rather than killed.
/// </para>
/// <para>
/// <b>Stop finalizes without copying.</b> The fragmented file is remuxed to a progressive one
/// with <c>+faststart</c> (<see cref="Mp4Finalizer"/>), and the result is renamed into
/// <c>attachments/</c>. One telemetry line records every number needed to tell a slow stop, a
/// starved input or a failed remux apart.
/// </para>
/// </remarks>
internal sealed class FfmpegRecordingSession : IRecordingSession
{
    private const int STOP_GRACE_MS = 10_000;
    private const int PROGRESS_DRAIN_MS = 2_000;

    /// <summary>Below this an MP4 is a header and nothing else; it is discarded, not attached.</summary>
    private const long MIN_COMMITTED_BYTES = 4_096;
    private const int STDERR_TAIL_CHARS = 800;
    private const string PULSE_SOURCE_VARIABLE = "PULSE_SOURCE";
    private const int MICROSECONDS_PER_MILLISECOND = 1_000;
    private const int MILLISECONDS_PER_SECOND = 1_000;

    /// <summary>The file size is read at most this often on the progress thread, for the 2 GB cap.</summary>
    private const int SIZE_CHECK_INTERVAL_MS = 1_000;

    /// <summary>Saved video this much shorter than the wall time is worth telling the user about.</summary>
    private const int SHORTFALL_NOTICE_MS = RecordingHealthMonitor.LAG_THRESHOLD_MS * 2;

    private const string NOTICE_FRAGMENTED = "Saved without seek information; some players may not show its length.";
    private const string NOTICE_VIDEO_ONLY = "The audio track could not be saved; the video is intact.";

    private static readonly string[] _encoderErrorMarkers = ["nvenc", "amf", "qsv", "h264_mf", "encoder"];
    private static readonly string[] _microphoneErrorMarkers = ["dshow", "audio="];

    private readonly Process _process;
    private readonly IAttachmentFileStore _fileStore;
    private readonly FfmpegCapabilities _capabilities;
    private readonly string _ffmpegPath;
    private readonly string _encoder;
    private readonly string _outputPath;
    private readonly string _fileName;
    private readonly ILogSink _log;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly StringBuilder _stderr = new();
    private readonly TaskCompletionSource _exited = new();
    private readonly TaskCompletionSource _progressDrained = new();
    private readonly FfmpegProgressParser _parser = new();
    private readonly RecordingHealthMonitor _health = new();
    private readonly Lock _progressGate = new();
    private FfmpegProgress _last;
    private long _framesWritten;
    private long _outTimeMs;
    private long _lastSizeCheckMs;
    private int _stopSignalled;
    private volatile bool _stopRequested;
    private volatile bool _stoppedByCap;
    private bool _finished;

    /// <summary>The Windows loopback source, or null. Typed as IDisposable so the type is only touched behind OS checks.</summary>
    private IDisposable? _audioSource;

    private FfmpegRecordingSession(
        Process process,
        string ffmpegPath,
        FfmpegCapabilities capabilities,
        string encoder,
        IAttachmentFileStore fileStore,
        string outputPath,
        string fileName,
        CaptureRegion encoded,
        IDisposable? audioSource,
        ILogSink log)
    {
        _process = process;
        _ffmpegPath = ffmpegPath;
        _capabilities = capabilities;
        _encoder = encoder;
        _audioSource = audioSource;
        _fileStore = fileStore;
        _outputPath = outputPath;
        _fileName = fileName;
        _log = log;
        Width = encoded.Width;
        Height = encoded.Height;

        process.EnableRaisingEvents = true;
        process.Exited += OnExited;
        _ = Task.Run(PumpProgressAsync);
        _ = Task.Run(PumpErrorsAsync);
    }

    public event EventHandler<string>? Failed;

    public bool IsRunning => !_finished && !_process.HasExited;

    public int Width { get; }

    public int Height { get; }

    /// <summary>True when ffmpeg is present and the session can grab this platform's screen.</summary>
    public static bool IsAvailable(string? ffmpegPath)
    {
        if (ffmpegPath == null)
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return true;
        }

        return OperatingSystem.IsLinux()
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
            && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));
    }

    /// <summary>Decides everything, starts ffmpeg and returns the running session.</summary>
    /// <remarks>Call inside <c>Task.Run</c>: the probes may still be running, and audio setup and process start block.</remarks>
    public static async Task<FfmpegRecordingSession> StartAsync(
        string ffmpegPath,
        FfmpegCapabilities capabilities,
        IAttachmentFileStore fileStore,
        string outputPath,
        string fileName,
        CaptureRegion region,
        IReadOnlyList<CaptureDisplay> displays,
        RecordingOptions options,
        ILogSink log,
        CancellationToken cancellationToken)
    {
        var prepared = await FfmpegRecordingSetup.PrepareAsync(
            ffmpegPath, capabilities, outputPath, region, displays, options, log, cancellationToken);
        var plan = prepared.Plan;
        var audioSource = prepared.AudioSource;
        try
        {
            var arguments = FfmpegArgumentsBuilder.Build(plan);
            var fps = FfmpegArgumentsBuilder.EffectiveFramesPerSecond(plan.Encoder, options.FramesPerSecond);

            ProcessStartInfo start = new(ffmpegPath)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            // ALSA's Pulse plugin reads the source to capture from this variable, which is how
            // the sink monitor is reached by an ffmpeg that was built without a pulse input.
            if (prepared.PulseSource != null)
            {
                start.Environment[PULSE_SOURCE_VARIABLE] = prepared.PulseSource;
            }

            var process = Process.Start(start) ?? throw new ScreenCaptureException("ffmpeg could not be started.");

            log.Info(
                $"FfmpegRecordingSession - started - Encoder={plan.Encoder} Fps={fps} Grabber={plan.Grabber} Adapter={plan.Output?.AdapterIndex} "
                + $"Output={plan.Output?.OutputIndex} GpuFrames={plan.GpuFrames} D3d11ScaleListed={prepared.Filters.D3d11Scale} Audio={plan.Audio.Count} "
                + $"Region={plan.Region.Width}x{plan.Region.Height} Encoded={plan.Encoded.Width}x{plan.Encoded.Height}");
            log.Info("FfmpegRecordingSession - args - " + string.Join(" ", arguments.Select(FfmpegProcess.QuoteForLog)));

            return new FfmpegRecordingSession(
                process, ffmpegPath, capabilities, plan.Encoder, fileStore, outputPath, fileName, plan.Encoded, audioSource, log);
        }
        catch
        {
            audioSource?.Dispose();
            throw;
        }
    }

    public RecordingStats ReadStats()
    {
        long bytes = 0;
        try
        {
            FileInfo info = new(_outputPath);
            bytes = info.Exists ? info.Length : 0;
        }
        catch (IOException)
        {
            // The file is mid-write; the next tick will read it.
        }

        if (!_stopRequested)
        {
            EvaluateHealth();
        }

        long streamingSince;
        RecordingHealth state;
        lock (_progressGate)
        {
            streamingSince = _health.StreamingSinceWallMs;
            state = _health.State;
        }

        var wallMs = streamingSince < 0 ? 0 : _clock.ElapsedMilliseconds - streamingSince;
        var frames = Interlocked.Read(ref _framesWritten);
        return new RecordingStats(wallMs, frames, frames, 0, 0, 0, bytes) { MediaMs = Interlocked.Read(ref _outTimeMs), Health = state };
    }

    public async Task<RecordingResult> StopAsync()
    {
        if (_finished)
        {
            return Discarded(RecordingOutcome.Aborted);
        }

        _stopRequested = true;
        var stopRequestedAtMs = _clock.ElapsedMilliseconds;
        var stopClock = Stopwatch.StartNew();
        var killed = await ShutDownAsync();
        var stopLatencyMs = stopClock.ElapsedMilliseconds;
        _finished = true;
        var exitCode = _process.HasExited ? _process.ExitCode : -1;

        // NAudio joins its capture threads on dispose; never on the caller's (UI) thread.
        var (audioStats, reattached) = await Task.Run(DisposeAudio);

        // The last progress block arrives as ffmpeg finishes writing; it carries the final length.
        await Task.WhenAny(_progressDrained.Task, Task.Delay(PROGRESS_DRAIN_MS));
        var mediaMs = Interlocked.Read(ref _outTimeMs);
        long streamingSince;
        FfmpegProgress last;
        RecordingHealth health;
        lock (_progressGate)
        {
            streamingSince = _health.StreamingSinceWallMs;
            last = _last;
            health = _health.State;
        }

        var wallMs = streamingSince < 0 ? 0 : Math.Max(0, stopRequestedAtMs - streamingSince);
        var frames = Interlocked.Read(ref _framesWritten);

        void LogStopped(string finalize, long finalizeMs, long commitMs, long bytes) => _log.Info(
            $"FfmpegRecordingSession - stopped - ExitCode={exitCode} Killed={killed} StopLatencyMs={stopLatencyMs} WallMs={wallMs} "
            + $"MediaMs={mediaMs} Frames={frames} Dup={last.DupFrames} Drop={last.DropFrames} Health={health} "
            + $"AudioSilenceMs={audioStats.SilenceMs} AudioTrimmedMs={audioStats.TrimmedMs} AudioDroppedMs={audioStats.QueueDroppedMs} "
            + $"Reattached={reattached} Finalize={finalize} FinalizeMs={finalizeMs} CommitMs={commitMs} Bytes={bytes} StoppedByCap={_stoppedByCap}");

        FileInfo info = new(_outputPath);
        if (!info.Exists || info.Length < MIN_COMMITTED_BYTES || frames == 0)
        {
            LogStopped("Empty", 0, 0, info.Exists ? info.Length : 0);
            TryDeleteOutput();
            return Discarded(RecordingOutcome.DiscardedEmpty);
        }

        var staging = _fileStore.CreateStagingPath();
        var finalized = await Mp4Finalizer.FinalizeAsync(_ffmpegPath, _outputPath, staging, _log, CancellationToken.None);
        var finalizeMs = (long)finalized.Elapsed.TotalMilliseconds;
        if (finalized.Outcome == Mp4FinalizeOutcome.Unreadable)
        {
            LogStopped(finalized.Outcome.ToString(), finalizeMs, 0, info.Length);
            _log.Warn($"FfmpegRecordingSession - recording discarded: no readable movie. Detail={finalized.Detail}");
            TryDeleteOutput();
            return Discarded(RecordingOutcome.DiscardedUnreadable);
        }

        var commitClock = Stopwatch.StartNew();
        long size;
        try
        {
            size = await _fileStore.CommitStagedFileAsync(finalized.OutputPath!, _fileName, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _log.Error($"FfmpegRecordingSession - commit failed; the recording stays in tmp/ for recovery. Finalize={finalized.Outcome}", exception);
            if (finalized.OutputPath != _outputPath)
            {
                TryDelete(finalized.OutputPath!);
            }

            throw;
        }

        var commitMs = commitClock.ElapsedMilliseconds;
        TryDeleteOutput();
        LogStopped(finalized.Outcome.ToString(), finalizeMs, commitMs, size);

        var durationMs = finalized.DurationMs > 0 ? finalized.DurationMs : mediaMs > 0 ? mediaMs : _clock.ElapsedMilliseconds;
        var elapsed = (int)Math.Min(int.MaxValue, durationMs);
        return new RecordingResult(
            _fileName,
            size,
            Width,
            Height,
            (int)Math.Min(int.MaxValue, frames),
            elapsed,
            _stoppedByCap || elapsed >= RecordingFormat.MAX_RECORDING_SECONDS * 1000L,
            RecordingOutcome.Committed,
            BuildNotice(finalized.Outcome, wallMs, mediaMs));
    }

    private static string? BuildNotice(Mp4FinalizeOutcome outcome, long wallMs, long mediaMs)
    {
        List<string> notices = [];
        if (outcome == Mp4FinalizeOutcome.FragmentedAsIs)
        {
            notices.Add(NOTICE_FRAGMENTED);
        }
        else if (outcome == Mp4FinalizeOutcome.ProgressiveVideoOnly)
        {
            notices.Add(NOTICE_VIDEO_ONLY);
        }

        var shortfallMs = wallMs - mediaMs;
        if (mediaMs > 0 && shortfallMs > SHORTFALL_NOTICE_MS)
        {
            notices.Add($"The saved video is {shortfallMs / MILLISECONDS_PER_SECOND} s shorter than the time recorded; the log has details.");
        }

        return notices.Count == 0 ? null : string.Join(" ", notices);
    }

    public async Task AbortAsync()
    {
        if (_finished)
        {
            return;
        }

        _stopRequested = true;
        await ShutDownAsync();
        _finished = true;
        await Task.Run(DisposeAudio);
        TryDeleteOutput();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_finished)
        {
            await AbortAsync();
        }

        _process.Dispose();
    }

    private RecordingResult Discarded(RecordingOutcome outcome) =>
        new(_fileName, 0, Width, Height, 0, (int)Math.Min(int.MaxValue, _clock.ElapsedMilliseconds), false, outcome);

    /// <summary>Disposes the audio source and returns its last counters. Run on the pool.</summary>
    private (PcmWriterStats Stats, int Reattached) DisposeAudio()
    {
        var source = Interlocked.Exchange(ref _audioSource, null);
        if (source == null)
        {
            return (default, 0);
        }

        source.Dispose();
        return OperatingSystem.IsWindows() && source is Windows.WasapiLoopbackSource loopback
            ? (loopback.Stats, loopback.Reattachments)
            : (default, 0);
    }

    /// <summary>Asks ffmpeg to finish the file, and kills it only if that is ignored. True when it had to be killed.</summary>
    private async Task<bool> ShutDownAsync()
    {
        if (_process.HasExited)
        {
            return false;
        }

        SignalStop();
        var finished = await Task.WhenAny(_exited.Task, Task.Delay(STOP_GRACE_MS));
        if (finished == _exited.Task || _process.HasExited)
        {
            return false;
        }

        _log.Warn("FfmpegRecordingSession - ffmpeg ignored the stop request and was killed.");
        FfmpegProcess.TryKill(_process);
        await _exited.Task;
        return true;
    }

    /// <summary>The cap was reached: ffmpeg is asked to finish now, and the panel's tick collects the result.</summary>
    private void BeginGracefulStop(string reason)
    {
        _stoppedByCap = true;
        _stopRequested = true;
        _log.Info($"FfmpegRecordingSession - cap reached, stopping - Reason={reason}");
        SignalStop();
    }

    /// <summary>Sends the stop exactly once, whoever asks first: the cap or the user.</summary>
    private void SignalStop()
    {
        if (Interlocked.Exchange(ref _stopSignalled, 1) != 0 || _process.HasExited)
        {
            return;
        }

        FfmpegStopSignal.Signal(_process, _log, nameof(FfmpegRecordingSession));
    }

    private void OnExited(object? sender, EventArgs e)
    {
        _exited.TrySetResult();

        if (_stopRequested || _finished)
        {
            return;
        }

        var tail = StderrTail();
        if (ContainsAny(tail, _encoderErrorMarkers) || tail.Contains(_encoder, StringComparison.OrdinalIgnoreCase))
        {
            _capabilities.InvalidateEncoder(_encoder);
        }

        if (ContainsAny(tail, _microphoneErrorMarkers))
        {
            _capabilities.InvalidateMicrophone();
        }

        var message = "The recording stopped because ffmpeg exited: " + (tail.Length == 0 ? "no error text was given." : tail.Trim());
        _log.Error($"FfmpegRecordingSession - exited early. ExitCode={_process.ExitCode} Stderr={tail}");
        Failed?.Invoke(this, message);
    }

    private static bool ContainsAny(string text, string[] markers)
    {
        foreach (var marker in markers)
        {
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private async Task PumpProgressAsync()
    {
        try
        {
            while (await _process.StandardOutput.ReadLineAsync() is { } line)
            {
                if (_parser.Accept(line) is { } snapshot)
                {
                    OnProgress(snapshot);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The pipe closed with the process; nothing more to read.
        }
        finally
        {
            _progressDrained.TrySetResult();
        }
    }

    private void OnProgress(FfmpegProgress snapshot)
    {
        lock (_progressGate)
        {
            _last = snapshot;
        }

        Interlocked.Exchange(ref _framesWritten, snapshot.Frame);
        if (snapshot.OutTimeUs > 0)
        {
            Interlocked.Exchange(ref _outTimeMs, snapshot.OutTimeUs / MICROSECONDS_PER_MILLISECOND);
        }

        if (_stopRequested)
        {
            return;
        }

        EvaluateHealth();
        EnforceCaps();
    }

    /// <summary>Samples health with the latest progress; also called from <see cref="ReadStats"/>, so a silent ffmpeg still reads as stalled.</summary>
    private void EvaluateHealth()
    {
        RecordingHealth before;
        RecordingHealth after;
        long lagMs;
        FfmpegProgress last;
        lock (_progressGate)
        {
            before = _health.State;
            after = _health.Observe(_clock.ElapsedMilliseconds, _last);
            lagMs = _health.LagMs;
            last = _last;
        }

        if (before == after)
        {
            return;
        }

        var line =
            $"FfmpegRecordingSession - health - State={after} LagMs={lagMs} Frame={last.Frame} Dup={last.DupFrames} Drop={last.DropFrames} "
            + $"Speed={last.Speed} Stderr={StderrTail().Trim()}";
        if (after is RecordingHealth.Lagging or RecordingHealth.Stalled)
        {
            _log.Warn(line);
        }
        else
        {
            _log.Info(line);
        }
    }

    /// <summary>Ten minutes of media time or 2 GB on disk ends the recording gracefully, from here rather than the UI timer.</summary>
    private void EnforceCaps()
    {
        long streamingSince;
        lock (_progressGate)
        {
            streamingSince = _health.StreamingSinceWallMs;
        }

        var wallMs = _clock.ElapsedMilliseconds;
        if (streamingSince >= 0 && wallMs - streamingSince >= RecordingFormat.MAX_RECORDING_SECONDS * (long)MILLISECONDS_PER_SECOND)
        {
            BeginGracefulStop("Duration");
            return;
        }

        if (wallMs - _lastSizeCheckMs < SIZE_CHECK_INTERVAL_MS)
        {
            return;
        }

        _lastSizeCheckMs = wallMs;
        try
        {
            FileInfo info = new(_outputPath);
            if (info.Exists && info.Length >= RecordingFormat.MAX_RECORDING_BYTES)
            {
                BeginGracefulStop("Size");
            }
        }
        catch (IOException)
        {
            // Mid-write; the next block checks again.
        }
    }

    private async Task PumpErrorsAsync()
    {
        try
        {
            while (await _process.StandardError.ReadLineAsync() is { } line)
            {
                lock (_stderr)
                {
                    _stderr.AppendLine(line);
                    if (_stderr.Length > STDERR_TAIL_CHARS * 2)
                    {
                        _stderr.Remove(0, _stderr.Length - STDERR_TAIL_CHARS);
                    }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Same as above.
        }
    }

    private string StderrTail()
    {
        lock (_stderr)
        {
            return _stderr.ToString();
        }
    }

    private void TryDeleteOutput() => TryDelete(_outputPath);

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // tmp/ is swept on the next start.
            _log.Warn($"FfmpegRecordingSession - could not delete a temporary file. File={Path.GetFileName(path)} Error={exception.Message}");
        }
    }
}
