namespace NotPad.Core.Recording.Editing;

/// <summary>What a cut wrote: the new recording's frame count and duration.</summary>
internal readonly record struct NxrecCutResult(int FrameCount, int DurationMs);

/// <summary>
/// Writes the kept parts of a .nxrec into a new one by copying frame payloads byte for byte: frames are independent
/// JPEG/PNG images, so a cut needs no decode and loses nothing.
/// </summary>
/// <remarks>
/// Timestamps are non-uniform (a frame that did not change is never written again), so the frame on screen at a cut-in
/// point is usually one stamped earlier. It is re-emitted at the start of each kept range; without it the result would
/// show the wrong picture until the next change.
/// </remarks>
internal static class NxrecCutter
{
    /// <summary>
    /// How far the edit's idea of the source length may differ from the reader's: the editor takes the length from the
    /// same reader, so a larger gap means the list was made for a different recording.
    /// </summary>
    private const int SOURCE_DURATION_TOLERANCE_MS = 1_000;
    private const int PROGRESS_EVERY_FRAMES = 16;
    private const string WRONG_SOURCE_MESSAGE = "This edit was made for a recording of a different length.";

    /// <summary>
    /// Copies <paramref name="edits"/>' kept ranges of <paramref name="source"/> into <paramref name="destination"/>,
    /// which is left open. Reports progress from 0 to 1.
    /// </summary>
    /// <exception cref="RecordingFormatException">A source frame failed its checksum.</exception>
    /// <exception cref="InvalidOperationException">The list does not fit the source, or nothing would be written.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; the destination holds a partial, unfinalized recording.</exception>
    public static NxrecCutResult Cut(
        RecordingReader source,
        EditDecisionList edits,
        Stream destination,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (Math.Abs(edits.SourceDurationMs - source.DurationMs) > SOURCE_DURATION_TOLERANCE_MS)
        {
            throw new InvalidOperationException(WRONG_SOURCE_MESSAGE);
        }

        var reason = edits.WhyNotSavable;
        if (reason != null || source.FrameCount == 0)
        {
            throw new InvalidOperationException(reason ?? EditDecisionList.NOTHING_TO_SAVE_MESSAGE);
        }

        var plan = PlanFrames(source, edits);
        var durationMs = (int)edits.ResultDurationMs;

        using var writer = RecordingWriter.Create(destination, source.Width, source.Height, source.Codec, source.StartedUtc, leaveOpen: true);
        for (var written = 0; written < plan.Count; written++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (index, timestampMs) = plan[written];
            writer.WriteFrame(timestampMs, source.ReadFramePayload(index));

            if (written % PROGRESS_EVERY_FRAMES == 0)
            {
                progress?.Report((double)written / plan.Count);
            }
        }

        writer.Complete(durationMs);
        progress?.Report(1);
        return new NxrecCutResult(writer.FrameCount, durationMs);
    }

    /// <summary>Which source frame goes out at which result timestamp, in order.</summary>
    private static List<(int Index, int TimestampMs)> PlanFrames(RecordingReader source, EditDecisionList edits)
    {
        List<(int Index, int TimestampMs)> plan = [];
        long offset = 0;
        foreach (var range in edits.Kept)
        {
            // FindFrameIndexAt gives the frame on screen at the cut-in, which may be stamped well before it.
            var first = source.FindFrameIndexAt((int)range.StartMs);
            plan.Add((first, (int)offset));

            for (var index = first + 1; index < source.FrameCount && source.Frames[index].TimestampMs < range.EndMs; index++)
            {
                plan.Add((index, (int)(offset + source.Frames[index].TimestampMs - range.StartMs)));
            }

            offset += range.LengthMs;
        }

        return plan;
    }
}
