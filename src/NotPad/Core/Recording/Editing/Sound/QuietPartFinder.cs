namespace NotPad.Core.Recording.Editing.Sound;

/// <summary>
/// Finds the quiet stretches of a recording from its waveform: runs of buckets whose loudest sample stays under a level
/// for at least a length, within what is kept. The pauses in a screen recording, ready to be removed in one go.
/// </summary>
/// <remarks>
/// <para>
/// A bucket is quiet when neither its lowest nor its highest sample reaches the level. A run is measured within each
/// kept part, so a pause that a cut already shortened is judged by what is left of it.
/// </para>
/// <para>
/// Each quiet part found leaves <see cref="PADDING_MS"/> of its quiet either side where sound meets it, so a word that
/// trails off or starts softly is not clipped; at the very start or end of the recording there is nothing to protect,
/// and the quiet is taken to the edge.
/// </para>
/// </remarks>
internal static class QuietPartFinder
{
    /// <summary>The quiet left either side of a quiet part where it meets sound.</summary>
    internal const long PADDING_MS = 150;

    /// <summary>A quiet part shorter than this once padded is not worth suggesting.</summary>
    internal const long MIN_PART_MS = 100;

    private const double DECIBELS_PER_DECADE = 20;

    /// <summary>A level in decibels below full scale (-40) as a sample amplitude (0.01).</summary>
    public static float LevelFromDecibels(double decibels) => (float)Math.Pow(10, decibels / DECIBELS_PER_DECADE);

    /// <summary>
    /// The quiet parts of the kept ranges: at least <paramref name="minLengthMs"/> long with no sample at or above
    /// <paramref name="level"/>, padded as the remarks say, in time order.
    /// </summary>
    public static IReadOnlyList<TimeRange> Find(AudioPeaks peaks, IReadOnlyList<TimeRange> kept, float level, long minLengthMs)
    {
        List<TimeRange> found = [];
        if (peaks.DurationMs <= 0 || peaks.BucketCount == 0)
        {
            return found;
        }

        foreach (var run in QuietRuns(peaks, level))
        {
            foreach (var part in kept)
            {
                var start = Math.Max(run.StartMs, part.StartMs);
                var end = Math.Min(run.EndMs, part.EndMs);
                if (end - start < Math.Max(1, minLengthMs))
                {
                    continue;
                }

                var padded = Pad(new TimeRange(start, end), peaks.DurationMs);
                if (padded.LengthMs >= MIN_PART_MS)
                {
                    found.Add(padded);
                }
            }
        }

        return [.. found.OrderBy(range => range.StartMs)];
    }

    /// <summary>The runs of quiet buckets across the whole recording, in source time.</summary>
    private static List<TimeRange> QuietRuns(AudioPeaks peaks, float level)
    {
        List<TimeRange> runs = [];
        var count = peaks.BucketCount;
        int? runStart = null;
        for (var bucket = 0; bucket <= count; bucket++)
        {
            var quiet = bucket < count && Math.Max(-peaks.MinimumAt(bucket), peaks.MaximumAt(bucket)) < level;
            if (quiet)
            {
                runStart ??= bucket;
                continue;
            }

            if (runStart is { } first)
            {
                runs.Add(new TimeRange(BucketStartMs(peaks, first), BucketStartMs(peaks, bucket)));
                runStart = null;
            }
        }

        return runs;
    }

    private static long BucketStartMs(AudioPeaks peaks, int bucket) =>
        bucket >= peaks.BucketCount ? peaks.DurationMs : (long)Math.Round((double)bucket * peaks.DurationMs / peaks.BucketCount);

    /// <summary>Pulls each end in by <see cref="PADDING_MS"/>, except an end at the edge of the recording.</summary>
    private static TimeRange Pad(TimeRange range, long durationMs)
    {
        var start = range.StartMs <= 0 ? 0 : range.StartMs + PADDING_MS;
        var end = range.EndMs >= durationMs ? durationMs : range.EndMs - PADDING_MS;
        return end > start ? new TimeRange(start, end) : new TimeRange(start, start);
    }
}
