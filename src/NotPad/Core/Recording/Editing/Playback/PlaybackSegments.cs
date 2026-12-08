namespace NotPad.Core.Recording.Editing.Playback;

/// <summary>
/// What playing from a moment plays: the kept parts from there on, back to back, as the saved result will. Played
/// time counts from the start of the first segment; <see cref="SourceAt(IReadOnlyList{TimeRange}, double)"/> turns it back into a source moment.
/// </summary>
internal static class PlaybackSegments
{
    /// <summary>
    /// The kept source spans from <paramref name="fromMs"/> on: the rest of the kept part it is in (or the next kept
    /// part, from a cut), then every part the result plays after it, in the result's order, each cut where its speed
    /// changes so a span plays at one speed.
    /// Empty when nothing is kept after it.
    /// </summary>
    public static IReadOnlyList<TimeRange> From(EditDecisionList edits, long fromMs)
    {
        List<TimeRange> segments = [];
        if (edits.NextKeptMs(fromMs) is not { } start)
        {
            return segments;
        }

        // In the result's order: the piece the start is in, then every piece the result plays after it.
        foreach (var piece in edits.Pieces)
        {
            if (segments.Count > 0)
            {
                segments.Add(piece.Source);
            }
            else if (piece.Source.Contains(start))
            {
                segments.Add(new TimeRange(start, piece.Source.EndMs));
            }
        }

        return segments;
    }

    /// <summary>How many times as fast <paramref name="segment"/> plays: the speed (or ramp step) it lies in, or 1.</summary>
    public static double FactorOf(TimeRange segment, IReadOnlyList<SpeedRange> spedUp)
    {
        foreach (var speed in spedUp)
        {
            if (speed.Range.Contains(segment.StartMs))
            {
                return speed.Factor;
            }
        }

        return 1;
    }

    /// <summary>
    /// The source moment reached after <paramref name="playedMs"/> of playing <paramref name="segments"/> at
    /// <paramref name="speed"/>, each sped-up segment faster again; null once everything has played.
    /// </summary>
    public static double? SourceAt(IReadOnlyList<TimeRange> segments, IReadOnlyList<SpeedRange> spedUp, double speed, double playedMs)
    {
        var remaining = Math.Max(0, playedMs);
        foreach (var segment in segments)
        {
            var rate = speed * FactorOf(segment, spedUp);
            var length = segment.LengthMs / rate;
            if (remaining < length)
            {
                return segment.StartMs + (remaining * rate);
            }

            remaining -= length;
        }

        return null;
    }

    /// <summary>How long <paramref name="segments"/> take to play at <paramref name="speed"/>, the sped-up ones faster again.</summary>
    public static double PlayedMs(IReadOnlyList<TimeRange> segments, IReadOnlyList<SpeedRange> spedUp, double speed)
    {
        double total = 0;
        foreach (var segment in segments)
        {
            total += segment.LengthMs / (speed * FactorOf(segment, spedUp));
        }

        return total;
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
