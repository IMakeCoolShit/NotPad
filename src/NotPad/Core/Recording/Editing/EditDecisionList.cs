namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Which parts of a recording are kept, in source time: the whole edit as data, so undo is a stack of these and
/// saving is a pure function of one.
/// </summary>
/// <remarks>
/// Immutable: every operation returns a new list. The kept ranges are always sorted, non-overlapping, never touching
/// (touching ranges are merged) and inside the source. An operation that would keep nothing throws instead of
/// returning an empty list, so an editor never holds an edit with nothing in it.
/// <para>
/// Split points divide a kept range into <see cref="Segments"/> the editor can select and remove one at a time. They
/// change nothing that is saved or played: only <see cref="Kept"/> does. A split point is always strictly inside a
/// kept range; one an operation leaves on an edge or in a cut is dropped.
/// </para>
/// <para>
/// Muted ranges silence the sound there in the result while the picture stays. They are kept in source time,
/// sorted, merged and inside the source, and survive cuts and restores unchanged: a muted stretch that is cut simply
/// plays no part, and comes back muted if it is restored.
/// </para>
/// </remarks>
internal sealed class EditDecisionList
{
    /// <summary>Shortest result a save will produce; anything shorter is refused rather than writing a blink.</summary>
    public const long MIN_RESULT_MS = 250;

    internal const string NOTHING_LEFT_MESSAGE = "That would cut the whole recording.";
    internal const string NOTHING_TO_SAVE_MESSAGE = "Nothing is left to save.";
    internal const string TOO_SHORT_MESSAGE = "The result would be shorter than a quarter of a second.";
    internal const string SPLIT_IN_CUT_MESSAGE = "The playhead is on a part that is cut: move it onto a kept part to split there.";

    private EditDecisionList(
        long sourceDurationMs, List<TimeRange> kept, IEnumerable<long>? splitPoints = null, List<TimeRange>? muted = null, PictureLooks? looks = null)
    {
        SourceDurationMs = sourceDurationMs;
        Kept = Normalise(kept, sourceDurationMs);
        ResultDurationMs = Kept.Sum(range => range.LengthMs);
        IsUnchanged = Kept.Count == 1 && Kept[0].StartMs == 0 && Kept[0].EndMs == sourceDurationMs;
        SplitPoints = KeepInside(splitPoints, Kept);
        Segments = Divide(Kept, SplitPoints);
        Muted = muted == null ? [] : Normalise(muted, sourceDurationMs);
        Looks = looks ?? PictureLooks.None;
    }

    public long SourceDurationMs { get; }

    public IReadOnlyList<TimeRange> Kept { get; }

    /// <summary>Total kept length: the edited recording's duration.</summary>
    public long ResultDurationMs { get; }

    /// <summary>True when nothing has been removed; split points alone change nothing, and mutes are not removals.</summary>
    public bool IsUnchanged { get; }

    /// <summary>Where the sound is silenced in the result, in source time, sorted and merged.</summary>
    public IReadOnlyList<TimeRange> Muted { get; }

    /// <summary>What a save does to the picture: hidden areas, a crop, captions and fades.</summary>
    public PictureLooks Looks { get; }

    /// <summary>True when a save would differ from the original: something removed, some sound muted, or the picture changed.</summary>
    public bool HasChanges => !IsUnchanged || Muted.Count > 0 || !Looks.IsEmpty;

    /// <summary>Where kept ranges are divided, sorted; each strictly inside a kept range.</summary>
    public IReadOnlyList<long> SplitPoints { get; }

    /// <summary>The kept ranges divided at the split points: the parts the editor selects and removes one at a time.</summary>
    public IReadOnlyList<TimeRange> Segments { get; }

    /// <summary>What has been removed: the gaps before, between and after the kept ranges.</summary>
    public IReadOnlyList<TimeRange> Removed
    {
        get
        {
            List<TimeRange> removed = [];
            var previousEnd = 0L;
            foreach (var range in Kept)
            {
                if (range.StartMs > previousEnd)
                {
                    removed.Add(new TimeRange(previousEnd, range.StartMs));
                }

                previousEnd = range.EndMs;
            }

            if (previousEnd < SourceDurationMs)
            {
                removed.Add(new TimeRange(previousEnd, SourceDurationMs));
            }

            return removed;
        }
    }

    /// <summary>True when this and <paramref name="other"/> keep the same ranges with the same split points.</summary>
    public bool IsSameEdit(EditDecisionList other) =>
        ReferenceEquals(this, other)
        || (Kept.SequenceEqual(other.Kept) && SplitPoints.SequenceEqual(other.SplitPoints) && Muted.SequenceEqual(other.Muted)
            && Looks.IsSame(other.Looks));

    /// <summary>The whole recording, nothing removed.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The duration is not positive.</exception>
    public static EditDecisionList Whole(long sourceDurationMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceDurationMs);
        return new EditDecisionList(sourceDurationMs, [new TimeRange(0, sourceDurationMs)]);
    }

    /// <summary>Keeps only [startMs, endMs) of what is currently kept (trims both ends at once).</summary>
    /// <exception cref="RecordingEditException">Nothing kept lies inside the span.</exception>
    public EditDecisionList Trim(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        if (start == end)
        {
            return this;
        }

        List<TimeRange> kept = [];
        foreach (var range in Kept)
        {
            var from = Math.Max(range.StartMs, start);
            var to = Math.Min(range.EndMs, end);
            if (to > from)
            {
                kept.Add(new TimeRange(from, to));
            }
        }

        return WithKept(kept);
    }

    /// <summary>
    /// Moves the outer ends of what is kept to [startMs, endMs): inward trims, outward brings back what was trimmed.
    /// The cuts in between stay as they are. This is what dragging the timeline's end handles does.
    /// </summary>
    /// <exception cref="RecordingEditException">Nothing kept lies inside the span.</exception>
    public EditDecisionList Reframe(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return start == end ? this : WithKept(Reframe(Kept, start, end));
    }

    /// <summary>The ranges <see cref="Reframe(long, long)"/> would keep, for drawing a drag before it is applied.</summary>
    internal static List<TimeRange> Reframe(IReadOnlyList<TimeRange> kept, long startMs, long endMs)
    {
        List<TimeRange> reframed = [];
        foreach (var range in kept)
        {
            var from = Math.Max(range.StartMs, startMs);
            var to = Math.Min(range.EndMs, endMs);
            if (to > from)
            {
                reframed.Add(new TimeRange(from, to));
            }
        }

        // Only the outer ends grow: a start dragged into a cut further in stays trimmed to the next kept part.
        if (reframed.Count > 0 && startMs < kept[0].StartMs)
        {
            reframed[0] = new TimeRange(startMs, reframed[0].EndMs);
        }

        if (reframed.Count > 0 && endMs > kept[^1].EndMs)
        {
            reframed[^1] = new TimeRange(reframed[^1].StartMs, endMs);
        }

        return reframed;
    }

    /// <summary>Removes [startMs, endMs) from what is kept.</summary>
    /// <exception cref="RecordingEditException">The cut would remove everything that is left.</exception>
    public EditDecisionList Cut(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        if (start == end)
        {
            return this;
        }

        List<TimeRange> kept = [];
        foreach (var range in Kept)
        {
            if (range.EndMs <= start || range.StartMs >= end)
            {
                kept.Add(range);
                continue;
            }

            if (range.StartMs < start)
            {
                kept.Add(new TimeRange(range.StartMs, start));
            }

            if (range.EndMs > end)
            {
                kept.Add(new TimeRange(end, range.EndMs));
            }
        }

        return WithKept(kept);
    }

    /// <summary>
    /// Divides the kept range under <paramref name="sourceMs"/> there, making an edit point; a moment already on an edge
    /// or a split point changes nothing.
    /// </summary>
    /// <exception cref="RecordingEditException">The moment is in a part that is cut.</exception>
    public EditDecisionList Split(long sourceMs)
    {
        var range = Kept.FirstOrDefault(range => range.Contains(sourceMs));
        if (range.LengthMs == 0)
        {
            if (sourceMs >= 0 && sourceMs < SourceDurationMs)
            {
                throw new RecordingEditException(SPLIT_IN_CUT_MESSAGE);
            }

            return this;
        }

        return sourceMs == range.StartMs || SplitPoints.Contains(sourceMs)
            ? this
            : new EditDecisionList(SourceDurationMs, [.. Kept], SplitPoints.Append(sourceMs), [.. Muted], Looks);
    }

    /// <summary>
    /// Removes the split point at <paramref name="splitMs"/>, joining the two parts either side of it back into one; a
    /// moment that is not a split point changes nothing.
    /// </summary>
    public EditDecisionList Join(long splitMs) =>
        SplitPoints.Contains(splitMs)
            ? new EditDecisionList(SourceDurationMs, [.. Kept], SplitPoints.Where(point => point != splitMs), [.. Muted], Looks)
            : this;

    /// <summary>
    /// The split point nearest <paramref name="sourceMs"/> and no further than <paramref name="withinMs"/> from it, or
    /// null when there is none that close.
    /// </summary>
    public long? SplitPointNear(long sourceMs, long withinMs)
    {
        long? nearest = null;
        foreach (var point in SplitPoints)
        {
            var distance = Math.Abs(point - sourceMs);
            if (distance <= withinMs && (nearest == null || distance < Math.Abs(nearest.Value - sourceMs)))
            {
                nearest = point;
            }
        }

        return nearest;
    }

    /// <summary>Brings back [startMs, endMs): a part removed before is kept again, joining the parts either side.</summary>
    public EditDecisionList Restore(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return start == end ? this : WithKept([.. Kept, new TimeRange(start, end)]);
    }

    /// <summary>Silences the sound over [startMs, endMs) in the result; the picture there stays.</summary>
    public EditDecisionList Mute(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return start == end ? this : new EditDecisionList(SourceDurationMs, [.. Kept], SplitPoints, [.. Muted, new TimeRange(start, end)], Looks);
    }

    /// <summary>Brings the sound back over [startMs, endMs): the muted ranges lose whatever of them lies inside it.</summary>
    public EditDecisionList Unmute(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return start == end ? this : new EditDecisionList(SourceDurationMs, [.. Kept], SplitPoints, Subtract(Muted, start, end), Looks);
    }

    /// <summary>The muted range containing <paramref name="sourceMs"/>, or null where the sound plays.</summary>
    public TimeRange? MutedRangeAt(long sourceMs)
    {
        foreach (var range in Muted)
        {
            if (range.Contains(sourceMs))
            {
                return range;
            }
        }

        return null;
    }

    /// <summary>True when every moment of [startMs, endMs) is muted.</summary>
    public bool IsMuted(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return end > start && Muted.Any(range => range.StartMs <= start && range.EndMs >= end);
    }

    /// <summary>
    /// The muted stretches as they fall in the result: each kept part's muted share, moved to result time. A muted
    /// stretch running over a cut becomes one stretch on either side of the join, which meet.
    /// </summary>
    public IReadOnlyList<TimeRange> MutedInResult()
    {
        List<TimeRange> result = [];
        foreach (var muted in Muted)
        {
            result.AddRange(InResult(muted));
        }

        return Normalise(result, ResultDurationMs);
    }

    /// <summary>
    /// Where <paramref name="source"/> (a span of source time) falls in the result: its kept share, in result time,
    /// sorted and merged. Empty when all of it is cut.
    /// </summary>
    public IReadOnlyList<TimeRange> InResult(TimeRange source)
    {
        List<TimeRange> result = [];
        long offset = 0;
        foreach (var kept in Kept)
        {
            var from = Math.Max(kept.StartMs, source.StartMs);
            var to = Math.Min(kept.EndMs, source.EndMs);
            if (to > from)
            {
                result.Add(new TimeRange(offset + (from - kept.StartMs), offset + (to - kept.StartMs)));
            }

            offset += kept.LengthMs;
        }

        return Normalise(result, ResultDurationMs);
    }

    /// <summary>The same cuts, splits and mutes with <paramref name="looks"/> done to the picture.</summary>
    public EditDecisionList WithLooks(PictureLooks looks) =>
        new(SourceDurationMs, [.. Kept], SplitPoints, [.. Muted], looks);

    /// <summary>Source time to edited (result) time; null when the source moment was cut or is past the end.</summary>
    public long? ToResultMs(long sourceMs)
    {
        long offset = 0;
        foreach (var range in Kept)
        {
            if (range.Contains(sourceMs))
            {
                return offset + (sourceMs - range.StartMs);
            }

            if (sourceMs < range.StartMs)
            {
                return null;
            }

            offset += range.LengthMs;
        }

        return null;
    }

    /// <summary>Edited time to source time, clamped into the result.</summary>
    public long ToSourceMs(long resultMs)
    {
        var wanted = Math.Clamp(resultMs, 0, ResultDurationMs);
        long offset = 0;
        foreach (var range in Kept)
        {
            if (wanted < offset + range.LengthMs)
            {
                return range.StartMs + (wanted - offset);
            }

            offset += range.LengthMs;
        }

        return Kept[^1].EndMs;
    }

    /// <summary>The kept moment at or after <paramref name="sourceMs"/> (so playback skips a cut), or null past the end.</summary>
    public long? NextKeptMs(long sourceMs)
    {
        foreach (var range in Kept)
        {
            if (range.Contains(sourceMs))
            {
                return sourceMs;
            }

            if (sourceMs < range.StartMs)
            {
                return range.StartMs;
            }
        }

        return null;
    }

    /// <summary>Why this list cannot be saved, in words for the user, or null when it can.</summary>
    public string? WhyNotSavable =>
        ResultDurationMs <= 0 ? NOTHING_TO_SAVE_MESSAGE
        : ResultDurationMs < MIN_RESULT_MS ? TOO_SHORT_MESSAGE
        : null;

    /// <summary>True when a save would produce something: see <see cref="WhyNotSavable"/> for the reason when not.</summary>
    public bool IsSavable => WhyNotSavable == null;

    private static List<TimeRange> Normalise(List<TimeRange> ranges, long sourceDurationMs)
    {
        List<TimeRange> merged = [];
        foreach (var range in ranges
            .Select(range => new TimeRange(Math.Clamp(range.StartMs, 0, sourceDurationMs), Math.Clamp(range.EndMs, 0, sourceDurationMs)))
            .Where(range => range.LengthMs > 0)
            .OrderBy(range => range.StartMs))
        {
            if (merged.Count > 0 && range.StartMs <= merged[^1].EndMs)
            {
                merged[^1] = new TimeRange(merged[^1].StartMs, Math.Max(merged[^1].EndMs, range.EndMs));
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    /// <summary>The split points that are strictly inside a kept range, sorted and without repeats.</summary>
    private static long[] KeepInside(IEnumerable<long>? points, IReadOnlyList<TimeRange> kept) =>
        points == null ? [] : [.. points.Distinct().Where(point => kept.Any(range => point > range.StartMs && point < range.EndMs)).Order()];

    private static List<TimeRange> Divide(IReadOnlyList<TimeRange> kept, IReadOnlyList<long> splitPoints)
    {
        List<TimeRange> segments = [];
        var next = 0;
        foreach (var range in kept)
        {
            var start = range.StartMs;
            while (next < splitPoints.Count && splitPoints[next] < range.EndMs)
            {
                segments.Add(new TimeRange(start, splitPoints[next]));
                start = splitPoints[next];
                next++;
            }

            segments.Add(new TimeRange(start, range.EndMs));
        }

        return segments;
    }

    /// <summary>What is left of <paramref name="ranges"/> once [start, end) is taken out of them.</summary>
    private static List<TimeRange> Subtract(IReadOnlyList<TimeRange> ranges, long start, long end)
    {
        List<TimeRange> left = [];
        foreach (var range in ranges)
        {
            if (range.EndMs <= start || range.StartMs >= end)
            {
                left.Add(range);
                continue;
            }

            if (range.StartMs < start)
            {
                left.Add(new TimeRange(range.StartMs, start));
            }

            if (range.EndMs > end)
            {
                left.Add(new TimeRange(end, range.EndMs));
            }
        }

        return left;
    }

    private EditDecisionList WithKept(List<TimeRange> kept)
    {
        EditDecisionList next = new(SourceDurationMs, kept, SplitPoints, [.. Muted], Looks);
        if (next.Kept.Count == 0)
        {
            throw new RecordingEditException(NOTHING_LEFT_MESSAGE);
        }

        return next;
    }

    private (long Start, long End) Order(long startMs, long endMs)
    {
        var start = Math.Clamp(startMs, 0, SourceDurationMs);
        var end = Math.Clamp(endMs, 0, SourceDurationMs);
        return start <= end ? (start, end) : (end, start);
    }
}
