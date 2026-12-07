namespace NotPad.Core.Recording.Editing.Sound;

/// <summary>
/// A recording's sound as a waveform outline: the lowest and highest sample in each of a fixed number of equal slices
/// of its length, from -1 to 1. Bucket <c>i</c> covers <c>[i, i + 1) × DurationMs / BucketCount</c>.
/// </summary>
internal sealed class AudioPeaks
{
    private readonly float[] _minimums;
    private readonly float[] _maximums;
    private float? _loudest;

    public AudioPeaks(float[] minimums, float[] maximums, long durationMs)
    {
        if (minimums.Length != maximums.Length || minimums.Length == 0)
        {
            throw new ArgumentException("Peaks need one minimum and one maximum per bucket, and at least one bucket.", nameof(maximums));
        }

        _minimums = minimums;
        _maximums = maximums;
        DurationMs = durationMs;
    }

    public int BucketCount => _minimums.Length;

    public long DurationMs { get; }

    /// <summary>The loudest sample anywhere, 0 to 1: lets a quiet recording be drawn taller than its true level.</summary>
    /// <remarks>Worked out once: the lane asks on every rebuild, and a long recording has many buckets.</remarks>
    public float Loudest => _loudest ??= FindLoudest();

    public float MinimumAt(int bucket) => _minimums[bucket];

    public float MaximumAt(int bucket) => _maximums[bucket];

    /// <summary>The lowest and highest sample between two moments, for one pixel column of a drawn waveform.</summary>
    public (float Minimum, float Maximum) Between(double startMs, double endMs)
    {
        if (DurationMs <= 0)
        {
            return (0, 0);
        }

        var first = BucketAt(startMs);
        var last = Math.Max(first, BucketAt(Math.Max(startMs, endMs - 1)));
        var minimum = 0f;
        var maximum = 0f;
        for (var bucket = first; bucket <= last; bucket++)
        {
            minimum = Math.Min(minimum, _minimums[bucket]);
            maximum = Math.Max(maximum, _maximums[bucket]);
        }

        return (minimum, maximum);
    }

    private float FindLoudest()
    {
        var loudest = 0f;
        for (var index = 0; index < _minimums.Length; index++)
        {
            loudest = Math.Max(loudest, Math.Max(-_minimums[index], _maximums[index]));
        }

        return loudest;
    }

    private int BucketAt(double ms) => (int)Math.Clamp(Math.Floor(ms / DurationMs * BucketCount), 0, BucketCount - 1);
}
