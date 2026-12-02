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
/// <para>
/// <see cref="FileName"/> is the stored name under <c>attachments/</c>, not a path: the bytes
/// are already committed by the time this exists, and the attachment row is written from these
/// fields. <see cref="StoppedByCap"/> is here so the UI can say "stopped at the ten-minute
/// limit" rather than leaving the user to wonder why their recording ended on its own.
/// </para>
/// <para>
/// <b><see cref="Outcome"/> must be branched on, not inferred from <see cref="FrameCount"/>.</b>
/// <c>StopAsync</c> and <c>AbortAsync</c> share one finish task, so whichever arrives first
/// decides whether the file is kept and the second caller receives the other one's answer. Before
/// this field existed, a stop that lost that race returned seven frames and zero bytes for a file
/// that had already been deleted, and the caller went on to attach it.
/// </para>
/// <para>
/// <see cref="Notice"/> is a user-facing sentence about a kept file that is not quite what was
/// asked for (no audio, no seek index, shorter than the timer), appended verbatim by the panel.
/// </para>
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
