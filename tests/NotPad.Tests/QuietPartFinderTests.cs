using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;
using Xunit;

namespace NotPad.Tests;

/// <summary>Finding the quiet parts of a recording from its waveform: the level, the length, the padding and the cuts.</summary>
public sealed class QuietPartFinderTests
{
    private const long DURATION_MS = 10_000;
    private const long BUCKET_MS = 5;
    private const float LOUD = 0.5f;
    private const float HUM = 0.005f;

    private static readonly float _veryQuiet = QuietPartFinder.LevelFromDecibels(-40);

    [Fact]
    public void LevelFromDecibels_IsTheAmplitude()
    {
        Assert.Equal(0.01f, QuietPartFinder.LevelFromDecibels(-40), 4);
        Assert.Equal(1f, QuietPartFinder.LevelFromDecibels(0), 4);
    }

    [Fact]
    public void Find_PullsEachPartInFromTheSoundAroundIt_ButNotFromTheEdges()
    {
        var peaks = Peaks((0, 1_000, 0), (3_000, 5_000, 0), (9_000, DURATION_MS, 0));

        var found = QuietPartFinder.Find(peaks, [new TimeRange(0, DURATION_MS)], _veryQuiet, 1_000);

        Assert.Equal(
            [new TimeRange(0, 850), new TimeRange(3_150, 4_850), new TimeRange(9_150, DURATION_MS)],
            found);
    }

    [Fact]
    public void Find_ShorterThanTheLength_IsLeftAlone()
    {
        var peaks = Peaks((3_000, 3_900, 0));

        Assert.Empty(QuietPartFinder.Find(peaks, [new TimeRange(0, DURATION_MS)], _veryQuiet, 1_000));
        Assert.Equal([new TimeRange(3_150, 3_750)], QuietPartFinder.Find(peaks, [new TimeRange(0, DURATION_MS)], _veryQuiet, 500));
    }

    [Fact]
    public void Find_AHum_CountsAsQuietOnlyAtALouderLevel()
    {
        var peaks = Peaks((3_000, 5_000, HUM));

        Assert.Single(QuietPartFinder.Find(peaks, [new TimeRange(0, DURATION_MS)], _veryQuiet, 1_000));
        Assert.Empty(QuietPartFinder.Find(peaks, [new TimeRange(0, DURATION_MS)], QuietPartFinder.LevelFromDecibels(-50), 1_000));
    }

    [Fact]
    public void Find_MeasuresWhatIsKept_SoACutPauseIsJudgedByWhatIsLeft()
    {
        var peaks = Peaks((2_000, 6_000, 0));

        // The cut takes [3000, 5500) of the pause: 1000 ms is left before it, 500 ms after.
        var found = QuietPartFinder.Find(peaks, [new TimeRange(0, 3_000), new TimeRange(5_500, DURATION_MS)], _veryQuiet, 1_000);

        Assert.Equal([new TimeRange(2_150, 2_850)], found);
    }

    [Fact]
    public void Find_TooShortOncePadded_IsNotSuggested()
    {
        var peaks = Peaks((3_000, 3_350, 0));

        Assert.Empty(QuietPartFinder.Find(peaks, [new TimeRange(0, DURATION_MS)], _veryQuiet, 300));
    }

    /// <summary>Loud everywhere but the given stretches, which peak at the given level.</summary>
    private static AudioPeaks Peaks(params (long StartMs, long EndMs, float Level)[] quiet)
    {
        var count = (int)(DURATION_MS / BUCKET_MS);
        var minimums = new float[count];
        var maximums = new float[count];
        for (var bucket = 0; bucket < count; bucket++)
        {
            var ms = bucket * BUCKET_MS;
            var level = LOUD;
            foreach (var (startMs, endMs, quietLevel) in quiet)
            {
                if (ms >= startMs && ms < endMs)
                {
                    level = quietLevel;
                }
            }

            (minimums[bucket], maximums[bucket]) = (-level, level);
        }

        return new AudioPeaks(minimums, maximums, DURATION_MS);
    }
}
