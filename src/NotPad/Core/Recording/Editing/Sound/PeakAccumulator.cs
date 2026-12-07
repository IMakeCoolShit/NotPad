using System.Buffers.Binary;

namespace NotPad.Core.Recording.Editing.Sound;

/// <summary>
/// Folds a stream of mono float samples into <see cref="AudioPeaks"/> as it arrives, so a long recording's sound is
/// never held in memory: only one minimum and one maximum per bucket, plus up to three bytes of a split sample.
/// </summary>
/// <remarks>
/// Samples are placed by their index against the length the recording should have. Any beyond it (an audio track a
/// little longer than the video) go into the last bucket; buckets past a shorter track stay silent.
/// </remarks>
internal sealed class PeakAccumulator
{
    private const int BYTES_PER_SAMPLE = sizeof(float);

    private readonly float[] _minimums;
    private readonly float[] _maximums;
    private readonly long _expectedSamples;
    private readonly byte[] _partial = new byte[BYTES_PER_SAMPLE];
    private int _partialCount;

    public PeakAccumulator(int bucketCount, long expectedSamples)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bucketCount);
        _minimums = new float[bucketCount];
        _maximums = new float[bucketCount];
        _expectedSamples = Math.Max(1, expectedSamples);
    }

    public long SamplesSeen { get; private set; }

    public void Add(ReadOnlySpan<float> samples)
    {
        foreach (var sample in samples)
        {
            AddOne(sample);
        }
    }

    /// <summary>Adds little-endian 32-bit float PCM, which may split a sample across two calls.</summary>
    public void AddBytes(ReadOnlySpan<byte> pcm)
    {
        if (_partialCount > 0)
        {
            var take = Math.Min(BYTES_PER_SAMPLE - _partialCount, pcm.Length);
            pcm[..take].CopyTo(_partial.AsSpan(_partialCount));
            _partialCount += take;
            pcm = pcm[take..];
            if (_partialCount < BYTES_PER_SAMPLE)
            {
                return;
            }

            AddOne(BinaryPrimitives.ReadSingleLittleEndian(_partial));
            _partialCount = 0;
        }

        var whole = pcm.Length - (pcm.Length % BYTES_PER_SAMPLE);
        for (var offset = 0; offset < whole; offset += BYTES_PER_SAMPLE)
        {
            AddOne(BinaryPrimitives.ReadSingleLittleEndian(pcm.Slice(offset, BYTES_PER_SAMPLE)));
        }

        pcm[whole..].CopyTo(_partial);
        _partialCount = pcm.Length - whole;
    }

    public AudioPeaks ToPeaks(long durationMs) => new((float[])_minimums.Clone(), (float[])_maximums.Clone(), durationMs);

    private void AddOne(float sample)
    {
        // A damaged frame can decode to NaN or a spike past full scale; neither should stretch the drawing.
        var value = float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f;
        var bucket = (int)Math.Min(_minimums.Length - 1, SamplesSeen * _minimums.Length / _expectedSamples);
        if (value < _minimums[bucket])
        {
            _minimums[bucket] = value;
        }

        if (value > _maximums[bucket])
        {
            _maximums[bucket] = value;
        }

        SamplesSeen++;
    }
}
