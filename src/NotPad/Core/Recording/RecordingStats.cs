namespace NotPad.Core.Recording;

/// <summary>A snapshot of the recorder's counters, taken for the UI to display.</summary>
/// <remarks>
/// <para>
/// A consistent snapshot assembled on demand from <c>Interlocked</c> counters, polled by the UI.
/// Elided frames were identical and skipped on purpose; dropped frames were lost because the encoder
/// could not keep up; failed frames made the encoder throw.
/// </para>
/// <para>
/// The four buckets must add up to <see cref="FramesCaptured"/>: each path returns one pooled buffer,
/// so a mismatch means a leaked buffer.
/// </para>
/// </remarks>
internal readonly record struct RecordingStats(
    long ElapsedMs,
    long FramesCaptured,
    long FramesWritten,
    long FramesDropped,
    long FramesElided,
    long FramesFailed,
    long BytesWritten)
{
    public static readonly RecordingStats Empty = new(0, 0, 0, 0, 0, 0, 0);

    /// <summary>
    /// Media time written so far, which is what the saved file will play for. For an ffmpeg
    /// session <see cref="ElapsedMs"/> is wall time since media first appeared, so the two differ
    /// by exactly how far the recording has fallen behind.
    /// </summary>
    public long MediaMs { get; init; }

    /// <summary>Whether the recorder is keeping up. The in-process recorder has no such signal and reports healthy.</summary>
    public RecordingHealth Health { get; init; } = RecordingHealth.Healthy;

    /// <summary>
    /// Fraction of captured frames the encoder could not keep up with. Above a quarter, the UI
    /// suggests a lower quality setting.
    /// </summary>
    public double DroppedFraction => FramesCaptured == 0 ? 0d : (double)FramesDropped / FramesCaptured;

    /// <summary>True when every captured frame took exactly one of the four accounted-for paths.</summary>
    public bool IsAccountingBalanced =>
        FramesCaptured == FramesWritten + FramesElided + FramesDropped + FramesFailed;
}
