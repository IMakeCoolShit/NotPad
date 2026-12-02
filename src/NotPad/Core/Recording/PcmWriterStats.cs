namespace NotPad.Core.Recording;

/// <summary>What the clock-locked writer did, in frames, for the stop telemetry line.</summary>
internal readonly record struct PcmWriterStats(
    long RealFramesWritten, long SilenceFramesWritten, long TrimmedFrames, long QueueDroppedFrames, long MaxLagMs, int SampleRate)
{
    public long SilenceMs => ToMilliseconds(SilenceFramesWritten);

    public long TrimmedMs => ToMilliseconds(TrimmedFrames);

    public long QueueDroppedMs => ToMilliseconds(QueueDroppedFrames);

    private long ToMilliseconds(long frames) => SampleRate == 0 ? 0 : frames * 1000 / SampleRate;
}
