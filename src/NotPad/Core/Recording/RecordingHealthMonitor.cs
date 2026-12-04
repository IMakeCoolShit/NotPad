namespace NotPad.Core.Recording;

/// <summary>Decides from ffmpeg's progress whether a recording is stuck or falling behind.</summary>
/// <remarks>
/// Surfaces a starved input that throttles the encoder while the timer keeps counting. Lag is wall
/// time since the first media minus media written; a stall is a frame counter that does not move; both
/// start at the first media block because encoder start-up is not a fault. Pure and unsynchronised
/// (the session locks); lagging clears below half the threshold so it does not flap.
/// </remarks>
internal sealed class RecordingHealthMonitor
{
    /// <summary>Behind by this much the saved video is visibly shorter than the timer; well above normal mux jitter.</summary>
    internal const int LAG_THRESHOLD_MS = 1_500;

    /// <summary>ffmpeg reports twice a second; four silent reports in a row is not jitter.</summary>
    internal const int STALL_THRESHOLD_MS = 2_000;

    private const long MICROSECONDS_PER_MILLISECOND = 1_000;

    private long _wallAtFirstMs = -1;
    private long _outTimeAtFirstUs;
    private long _lastFrame;
    private long _lastFrameChangeWallMs;

    public RecordingHealth State { get; private set; } = RecordingHealth.Starting;

    /// <summary>Wall ms at which media first appeared, or -1 before then.</summary>
    public long StreamingSinceWallMs => _wallAtFirstMs;

    public long LagMs { get; private set; }

    /// <summary>Takes one sample (a new block, or the last one again on a timer tick) and returns the state after it.</summary>
    public RecordingHealth Observe(long wallMs, FfmpegProgress progress)
    {
        if (_wallAtFirstMs < 0)
        {
            if (progress.OutTimeUs <= 0)
            {
                return State;
            }

            _wallAtFirstMs = wallMs;
            _outTimeAtFirstUs = progress.OutTimeUs;
            _lastFrame = progress.Frame;
            _lastFrameChangeWallMs = wallMs;
            State = RecordingHealth.Healthy;
            return State;
        }

        if (progress.Frame > _lastFrame)
        {
            _lastFrame = progress.Frame;
            _lastFrameChangeWallMs = wallMs;
        }

        LagMs = Math.Max(0, (wallMs - _wallAtFirstMs) - ((progress.OutTimeUs - _outTimeAtFirstUs) / MICROSECONDS_PER_MILLISECOND));

        var wasUnhealthy = State is RecordingHealth.Lagging or RecordingHealth.Stalled;
        if (wallMs - _lastFrameChangeWallMs >= STALL_THRESHOLD_MS)
        {
            State = RecordingHealth.Stalled;
        }
        else if (LagMs >= LAG_THRESHOLD_MS || (wasUnhealthy && LagMs >= LAG_THRESHOLD_MS / 2))
        {
            State = RecordingHealth.Lagging;
        }
        else
        {
            State = RecordingHealth.Healthy;
        }

        return State;
    }
}
