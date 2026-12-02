namespace NotPad.Core.Recording;

/// <summary>A snapshot of the recorder's counters, taken for the UI to display.</summary>
/// <remarks>
/// <para>
/// <b>This is a copy, not a window onto live state.</b> The session keeps its counters as
/// <c>Interlocked</c>-updated fields on the worker threads and assembles one of these on demand,
/// so the UI reads six consistent numbers rather than six fields that may each be a different
/// age. A 250 ms timer polls it; nothing larger than these six longs ever crosses from the
/// recording threads to the UI thread, and certainly never a frame.
/// </para>
/// <para>
/// <see cref="FramesDropped"/>, <see cref="FramesElided"/> and <see cref="FramesFailed"/> mean
/// three different things and the differences matter. Elided frames are identical to the one
/// before and were skipped on purpose — that is the compression. Dropped frames were distinct
/// and were lost because the encoder could not keep up, which is a quality problem worth telling
/// the user about. Failed frames reached the encoder and it threw, which is a broken recording
/// rather than a slow one.
/// </para>
/// <para>
/// <b>The four buckets must add up to <see cref="FramesCaptured"/>, and that is a leak
/// detector.</b> Each path is responsible for returning one pooled 8 MB buffer, so a frame in no
/// bucket means a buffer went somewhere unaccounted for. <see cref="FramesFailed"/> exists
/// because without it an encoder error broke the sum for a benign reason, and a real leak would
/// then have been indistinguishable from a disk filling up.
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
