using NotPad.Core.Imaging;

namespace NotPad.Core.Recording.Editing;

/// <summary>What a cut wrote: the new recording's frame count, duration and picture size.</summary>
internal readonly record struct NxrecCutResult(int FrameCount, int DurationMs, int Width, int Height);

/// <summary>
/// Writes the kept parts of a .nxrec into a new one by copying frame payloads byte for byte: frames are independent
/// JPEG/PNG images, so a cut needs no decode and loses nothing.
/// </summary>
/// <remarks>
/// <para>
/// Timestamps are non-uniform (a frame that did not change is never written again), so the frame on screen at a cut-in
/// point is usually one stamped earlier. It is re-emitted at the start of each kept range; without it the result would
/// show the wrong picture until the next change.
/// </para>
/// <para>
/// When the edit changes the picture (hidden areas, a crop, captions, fades) the frames are drawn on instead
/// (<see cref="PictureLooksPainter"/>) and encoded again in the source's own format. The frame on screen is also
/// written again wherever something starts or stops showing, and every <see cref="FADE_STEP_MS"/> through a fade, so a
/// still picture still fades and a caption appears on time.
/// </para>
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

    /// <summary>How often a fade's picture is written: thirty steps a second, smooth to the eye.</summary>
    internal const int FADE_STEP_MS = 33;

    /// <summary>The JPEG quality of a frame drawn on: high, as it is a second generation of the picture.</summary>
    internal const int DRAWN_JPEG_QUALITY = 90;

    /// <summary>
    /// Copies <paramref name="edits"/>' kept ranges of <paramref name="source"/> into <paramref name="destination"/>,
    /// which is left open. Reports progress from 0 to 1.
    /// </summary>
    /// <exception cref="RecordingFormatException">A source frame failed its checksum.</exception>
    /// <exception cref="RecordingEditException">The list does not fit the source, or nothing would be written.</exception>
    /// <exception cref="OperationCanceledException">Cancelled; the destination holds a partial, unfinalized recording.</exception>
    public static NxrecCutResult Cut(
        RecordingReader source,
        EditDecisionList edits,
        Stream destination,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        IImageCodec? codec = null)
    {
        if (Math.Abs(edits.SourceDurationMs - source.DurationMs) > SOURCE_DURATION_TOLERANCE_MS)
        {
            throw new RecordingEditException(WRONG_SOURCE_MESSAGE);
        }

        var reason = edits.WhyNotSavable;
        if (reason != null || source.FrameCount == 0)
        {
            throw new RecordingEditException(reason ?? EditDecisionList.NOTHING_TO_SAVE_MESSAGE);
        }

        var plan = PlanFrames(source, edits);
        var looks = edits.Looks;
        if (!looks.IsEmpty)
        {
            plan = AddLookMoments(plan, edits);
        }

        var durationMs = (int)edits.ResultDurationMs;
        var (width, height) = PictureLooksPainter.CroppedSize(source.Width, source.Height, looks, even: false);
        var drawer = codec ?? new SkiaImageCodec();

        using var writer = RecordingWriter.Create(destination, width, height, source.Codec, source.StartedUtc, leaveOpen: true);
        for (var written = 0; written < plan.Count; written++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (index, timestampMs) = plan[written];
            var payload = source.ReadFramePayload(index);
            writer.WriteFrame(timestampMs, looks.IsEmpty ? payload : Draw(drawer, source.Codec, payload, edits, timestampMs));

            if (written % PROGRESS_EVERY_FRAMES == 0)
            {
                progress?.Report((double)written / plan.Count);
            }
        }

        writer.Complete(durationMs);
        progress?.Report(1);
        return new NxrecCutResult(writer.FrameCount, durationMs, width, height);
    }

    /// <summary>One frame as the edit shows it at <paramref name="resultMs"/>: decoded, drawn on, encoded again.</summary>
    private static byte[] Draw(IImageCodec codec, RecordingCodec format, byte[] payload, EditDecisionList edits, int resultMs)
    {
        var sourceMs = edits.ToSourceMs(resultMs);
        PictureMoment moment = new(edits.Looks, sourceMs, edits.Looks.LevelAt(resultMs, edits.ResultDurationMs), ApplyCrop: true);
        using var decoded = codec.Decode(payload);
        using var drawn = PictureLooksPainter.Apply(decoded, moment);
        return format == RecordingCodec.Png
            ? codec.EncodePng(drawn.Bgra.AsSpan(0, drawn.PixelByteLength), drawn.Width, drawn.Height, drawn.Stride, 0)
            : codec.EncodeJpeg(drawn.Bgra.AsSpan(0, drawn.PixelByteLength), drawn.Width, drawn.Height, drawn.Stride, DRAWN_JPEG_QUALITY, 0);
    }

    /// <summary>
    /// The plan with the frame on screen written again wherever a hidden area or caption starts or stops showing, and
    /// through each fade, in result time; still in order, one frame per moment.
    /// </summary>
    private static List<(int Index, int TimestampMs)> AddLookMoments(List<(int Index, int TimestampMs)> plan, EditDecisionList edits)
    {
        SortedSet<long> moments = [];
        foreach (var shown in edits.Looks.Hidden.Select(area => area.Shown).Concat(edits.Looks.Captions.Select(caption => caption.Shown)))
        {
            foreach (var range in edits.InResult(shown))
            {
                moments.Add(range.StartMs);
                moments.Add(range.EndMs);
            }
        }

        var resultMs = edits.ResultDurationMs;
        var fadeMs = PictureLooks.FadeLengthMs(resultMs);
        if (edits.Looks.FadeIn)
        {
            for (long at = 0; at < fadeMs; at += FADE_STEP_MS)
            {
                moments.Add(at);
            }

            // The moment it ends, so a still picture is shown in full again rather than all but.
            moments.Add(fadeMs);
        }

        if (edits.Looks.FadeOut)
        {
            for (var at = resultMs - fadeMs; at < resultMs; at += FADE_STEP_MS)
            {
                moments.Add(at);
            }
        }

        Dictionary<int, int> byTime = [];
        foreach (var (index, timestampMs) in plan)
        {
            byTime[timestampMs] = index;
        }

        var next = 0;
        var onScreen = plan[0].Index;
        foreach (var moment in moments.Where(moment => moment >= 0 && moment < resultMs))
        {
            // The frame on screen then is the last one planned at or before it.
            while (next < plan.Count && plan[next].TimestampMs <= moment)
            {
                onScreen = plan[next].Index;
                next++;
            }

            byTime.TryAdd((int)moment, onScreen);
        }

        return [.. byTime.OrderBy(entry => entry.Key).Select(entry => (entry.Value, entry.Key))];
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
