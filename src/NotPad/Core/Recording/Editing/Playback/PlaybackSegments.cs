namespace NotPad.Core.Recording.Editing.Playback;

/// <summary>
/// What playing from a moment plays: the kept parts from there on, back to back, as the saved result will. Played
/// time counts from the start of the first segment; <see cref="SourceAt"/> turns it back into a source moment.
/// </summary>
internal static class PlaybackSegments
{
    /// <summary>
    /// The kept source spans from <paramref name="fromMs"/> on: the rest of the kept part it is in (or the next kept
    /// part, from a cut), then every later kept part. Empty when nothing is kept after it.
    /// </summary>
    public static IReadOnlyList<TimeRange> From(EditDecisionList edits, long fromMs)
    {
        List<TimeRange> segments = [];
        foreach (var range in edits.Kept)
        {
            var start = Math.Max(range.StartMs, fromMs);
            if (range.EndMs > start)
            {
                segments.Add(new TimeRange(start, range.EndMs));
            }
        }

        return segments;
    }

    public static long TotalMs(IReadOnlyList<TimeRange> segments)
    {
        long total = 0;
        foreach (var segment in segments)
        {
            total += segment.LengthMs;
        }

        return total;
    }

    /// <summary>
    /// The source moment reached after <paramref name="playedMs"/> of playing <paramref name="segments"/>: a cut is
    /// crossed in no time. Null once everything has played.
    /// </summary>
    public static double? SourceAt(IReadOnlyList<TimeRange> segments, double playedMs)
    {
        var remaining = Math.Max(0, playedMs);
        foreach (var segment in segments)
        {
            if (remaining < segment.LengthMs)
            {
                return segment.StartMs + remaining;
            }

            remaining -= segment.LengthMs;
        }

        return null;
    }
}
