namespace NotPad.Core.Recording;

internal sealed partial class FfmpegRecordingSession
{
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
}
