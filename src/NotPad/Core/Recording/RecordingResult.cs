namespace NotPad.Core.Recording;

/// <summary>How a recording ended, so a caller can tell a kept file from a discarded one.</summary>
/// <remarks>
/// <para>
/// This exists because a <see cref="RecordingResult"/> with a plausible frame count and a byte
/// size of zero is indistinguishable from a successful one by inspection, and the caller then
/// tries to attach a file that is not there. The outcome is stated rather than inferred.
/// </para>
/// </remarks>
internal enum RecordingOutcome
{
    /// <summary>The file is in <c>attachments/</c> and holds at least one frame. Attach it.</summary>
    Committed = 0,

    /// <summary>
    /// Nothing was captured, so nothing was kept. The staging file was deleted rather than
    /// committed as a 56-byte header and trailer that no player can show.
    /// </summary>
    DiscardedEmpty = 1,

    /// <summary>The caller asked for an abort, or disposed the session without stopping it.</summary>
    Aborted = 2,

    /// <summary>
    /// ffmpeg wrote bytes, but not a movie any player can open (no <c>moov</c> at all). Attaching
    /// it would leave a tile that never plays, so it is discarded and the user is told.
    /// </summary>
    DiscardedUnreadable = 3
}

/// <summary>What a finished recording turned out to be. Returned by <c>RecordingSession.StopAsync</c>.</summary>
/// <remarks>
/// <see cref="FileName"/> is the stored name under <c>attachments/</c>; the bytes are already
/// committed. Branch on <see cref="Outcome"/>, not <see cref="FrameCount"/>: stop and abort share one
/// finish task, so the second caller receives the first one's answer, possibly a deleted file.
/// <see cref="Notice"/> is a user-facing sentence about a kept file that is not quite what was asked for.
/// </remarks>
internal sealed record RecordingResult(
    string FileName,
    long ByteSize,
    int Width,
    int Height,
    int FrameCount,
    int DurationMs,
    bool StoppedByCap,
    RecordingOutcome Outcome,
    string? Notice = null)
{
    /// <summary>True when the bytes are in <c>attachments/</c> and an attachment row should follow.</summary>
    public bool IsCommitted => Outcome == RecordingOutcome.Committed;
}
