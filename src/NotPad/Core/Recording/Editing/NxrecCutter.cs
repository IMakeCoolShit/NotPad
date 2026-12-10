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
/// When the edit changes the picture (hidden areas, a crop, marks, close-ups, captions, fades) the frames are drawn
/// on instead (<see cref="PictureLooksPainter"/>) and encoded again in the source's own format. The frame on screen is
/// also written again wherever something starts or stops showing, and every <see cref="FADE_STEP_MS"/> through a fade,
/// a close-up's easing, an animated caption's or mark's coming and going and a card's background fading, each posed as
/// the preview poses it (<see cref="LookPoses"/>), so a still picture still fades, glides and animates, and a caption
/// appears on time.
/// </para>
/// <para>
/// A sped-up part is retimed: its frames are stamped closer together, and where they would come closer than
/// <see cref="MIN_SPED_FRAME_GAP_MS"/> only the later one is kept, so a part sped up eight times does not write eight
/// times the frames.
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

    /// <summary>The closest two frames of a sped-up part are written: sixty a second, as smooth as any screen shows.</summary>
    internal const int MIN_SPED_FRAME_GAP_MS = 16;

    /// <summary>The plan's index for a black picture, past the video's end under a caption or effect.</summary>
    private const int BLACK_FRAME = -1;

    private const int BGRA_BYTES_PER_PIXEL = 4;
    private const byte OPAQUE = 255;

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

        var black = edits.TailMs > 0 ? BlackPayload(drawer, source.Codec, source.Width, source.Height) : null;

        using var writer = RecordingWriter.Create(destination, width, height, source.Codec, source.StartedUtc, leaveOpen: true);
        for (var written = 0; written < plan.Count; written++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (index, timestampMs) = plan[written];
            var payload = index == BLACK_FRAME ? black! : source.ReadFramePayload(index);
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

    /// <summary>A black picture the source's size, in its format: what shows past the video's end.</summary>
    private static byte[] BlackPayload(IImageCodec codec, RecordingCodec format, int width, int height)
    {
        var bgra = new byte[width * height * BGRA_BYTES_PER_PIXEL];
        for (var alpha = BGRA_BYTES_PER_PIXEL - 1; alpha < bgra.Length; alpha += BGRA_BYTES_PER_PIXEL)
        {
            bgra[alpha] = OPAQUE;
        }

        var stride = width * BGRA_BYTES_PER_PIXEL;
        return format == RecordingCodec.Png
            ? codec.EncodePng(bgra, width, height, stride, 0)
            : codec.EncodeJpeg(bgra, width, height, stride, DRAWN_JPEG_QUALITY, 0);
    }

    /// <summary>One frame as the edit shows it at <paramref name="resultMs"/>: decoded, drawn on, encoded again.</summary>
    private static byte[] Draw(IImageCodec codec, RecordingCodec format, byte[] payload, EditDecisionList edits, int resultMs)
    {
        // Posed and faded as the preview has them at this moment: animated captions and marks, cards' backgrounds.
        PictureMoment moment = new(
            edits.LooksAt(resultMs),
            resultMs,
            edits.Looks.LevelAt(resultMs, edits.ResultDurationMs),
            ApplyCrop: true,
            edits.Looks.ZoomWindowAt(resultMs, edits),
            LookPoses.For(edits, resultMs),
            LookPoses.CardLevels(edits, resultMs));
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
        foreach (var played in edits.Looks.Hidden.Select(area => edits.EffectInResult(area.Shown))
            .Concat(edits.Looks.Captions.Select(caption => edits.TextInResult(caption.Shown)))
            .Concat(edits.Looks.Marks.Select(mark => edits.EffectInResult(mark.Shown))))
        {
            if (played is { } range)
            {
                moments.Add(range.StartMs);
                moments.Add(range.EndMs);
            }
        }

        // Through each animated caption's and mark's coming on and going off, and each card's background coming and
        // going, step by step, as the preview draws them (LookPoses).
        foreach (var (played, motion) in edits.Looks.Captions.Select(caption => (edits.TextInResult(caption.Shown), caption.Motion))
            .Concat(edits.Looks.Marks.Select(mark => (edits.EffectInResult(mark.Shown), mark.Motion))))
        {
            if (!motion.IsNone && played is { } range)
            {
                var length = (long)Math.Ceiling(motion.EndLengthMs(range.LengthMs));
                AddSteps(moments, range.StartMs, range.StartMs + length);
                AddSteps(moments, range.EndMs - length, range.EndMs);
            }
        }

        foreach (var card in edits.Looks.Captions.Where(caption => caption.IsCard))
        {
            if (edits.TextInResult(card.Shown) is { } range)
            {
                var length = PictureLooks.CardFadeMs(range);
                AddSteps(moments, range.StartMs, range.StartMs + length);
                AddSteps(moments, range.EndMs - length, range.EndMs);
            }
        }

        foreach (var zoom in edits.Looks.Zooms)
        {
            if (PictureLooks.ZoomTiming(zoom, edits) is not { } timing)
            {
                continue;
            }

            // Through the easing in and out, step by step; held in between, where the picture itself changes.
            for (var at = timing.StartMs; at < timing.StartMs + timing.EaseInMs; at += FADE_STEP_MS)
            {
                moments.Add(at);
            }

            moments.Add(timing.StartMs + timing.EaseInMs);
            for (var at = timing.EndMs - timing.EaseOutMs; at < timing.EndMs; at += FADE_STEP_MS)
            {
                moments.Add(at);
            }

            moments.Add(timing.EndMs);
        }

        var resultMs = edits.ResultDurationMs;

        // Black from the video's end on, under the captions and effects that run past it.
        if (edits.TailMs > 0)
        {
            moments.Add(edits.VideoDurationMs);
        }

        var fadeMs = PictureLooks.FadeLengthMs(resultMs, edits.Looks.FadeMs);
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

            byTime.TryAdd((int)moment, moment >= edits.VideoDurationMs ? BLACK_FRAME : onScreen);
        }

        return [.. byTime.OrderBy(entry => entry.Key).Select(entry => (entry.Value, entry.Key))];
    }

    /// <summary>Every <see cref="FADE_STEP_MS"/> from <paramref name="fromMs"/> up to <paramref name="toMs"/>, and that moment itself.</summary>
    private static void AddSteps(SortedSet<long> moments, long fromMs, long toMs)
    {
        for (var at = fromMs; at < toMs; at += FADE_STEP_MS)
        {
            moments.Add(at);
        }

        moments.Add(toMs);
    }

    /// <summary>Which source frame goes out at which result timestamp, in order, each timestamp later than the last.</summary>
    private static List<(int Index, int TimestampMs)> PlanFrames(RecordingReader source, EditDecisionList edits)
    {
        List<(int Index, int TimestampMs)> plan = [];
        foreach (var piece in edits.Pieces)
        {
            var range = piece.Source;
            var gap = piece.Factor > 1 ? MIN_SPED_FRAME_GAP_MS : 1;

            // FindFrameIndexAt gives the frame on screen at the cut-in, which may be stamped well before it.
            var first = source.FindFrameIndexAt((int)range.StartMs);
            Add(plan, first, OnOrAfter(piece.ResultStartMs), 1);

            for (var index = first + 1; index < source.FrameCount && source.Frames[index].TimestampMs < range.EndMs; index++)
            {
                Add(plan, index, OnOrAfter(piece.ToResult(source.Frames[index].TimestampMs)), gap);
            }
        }

        return plan;
    }

    /// <summary>
    /// The first whole millisecond at or after <paramref name="resultMs"/>: a frame due part-way through a millisecond
    /// shows from the next, so at every millisecond the saved frame is the one the preview shows there
    /// (<see cref="EditDecisionList.ToSourceMs"/> rounds down into the source).
    /// </summary>
    private static int OnOrAfter(double resultMs) => (int)Math.Ceiling(resultMs - 1e-9);

    /// <summary>
    /// Plans <paramref name="index"/> at <paramref name="timestampMs"/>; closer than <paramref name="gap"/> to the frame
    /// planned last, it takes that frame's place instead, so the later picture shows and the times keep rising.
    /// </summary>
    private static void Add(List<(int Index, int TimestampMs)> plan, int index, int timestampMs, int gap)
    {
        if (plan.Count > 0 && timestampMs - plan[^1].TimestampMs < gap)
        {
            plan[^1] = (index, plan[^1].TimestampMs);
            return;
        }

        plan.Add((index, timestampMs));
    }
}
