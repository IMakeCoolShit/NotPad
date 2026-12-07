namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Which parts of a recording are kept, in source time: the whole edit as data, so undo is a stack of these and
/// saving is a pure function of one.
/// </summary>
/// <remarks>
/// Immutable: every operation returns a new list. The kept ranges are always sorted, non-overlapping, never touching
/// (touching ranges are merged) and inside the source. An operation that would keep nothing throws instead of
/// returning an empty list, so an editor never holds an edit with nothing in it.
/// </remarks>
internal sealed class EditDecisionList
{
    /// <summary>Shortest result a save will produce; anything shorter is refused rather than writing a blink.</summary>
    public const long MIN_RESULT_MS = 250;

    internal const string NOTHING_LEFT_MESSAGE = "That would cut the whole recording.";
    internal const string NOTHING_TO_SAVE_MESSAGE = "Nothing is left to save.";
    internal const string TOO_SHORT_MESSAGE = "The result would be shorter than a quarter of a second.";

    private EditDecisionList(long sourceDurationMs, List<TimeRange> kept)
    {
        SourceDurationMs = sourceDurationMs;
        Kept = Normalise(kept, sourceDurationMs);
        ResultDurationMs = Kept.Sum(range => range.LengthMs);
        IsUnchanged = Kept.Count == 1 && Kept[0].StartMs == 0 && Kept[0].EndMs == sourceDurationMs;
    }

    public long SourceDurationMs { get; }

    public IReadOnlyList<TimeRange> Kept { get; }

    /// <summary>Total kept length: the edited recording's duration.</summary>
    public long ResultDurationMs { get; }

    /// <summary>True when nothing has been removed.</summary>
    public bool IsUnchanged { get; }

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

    private EditDecisionList WithKept(List<TimeRange> kept)
    {
        EditDecisionList next = new(SourceDurationMs, kept);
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
