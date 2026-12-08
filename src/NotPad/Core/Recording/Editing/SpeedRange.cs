namespace NotPad.Core.Recording.Editing;

/// <summary>A stretch of the recording (source time) played <paramref name="Factor"/> times faster in the result.</summary>
/// <param name="Range">Where, in source time; the parts of it that are cut simply play no part.</param>
/// <param name="Factor">How many times faster: one of <see cref="SpeedRange.Factors"/>.</param>
internal readonly record struct SpeedRange(TimeRange Range, int Factor)
{
    /// <summary>
    /// The fastest the sound is kept at, its pitch unchanged: past this it is a chatter nobody can follow, so a part sped
    /// up more plays silent.
    /// </summary>
    public const int MAX_SOUND_FACTOR = 4;

    internal const string NOT_A_FACTOR_MESSAGE = "A part can be sped up 2, 4 or 8 times.";

    /// <summary>The speeds offered: twice, four times and eight times as fast.</summary>
    public static IReadOnlyList<int> Factors { get; } = [2, 4, 8];

    /// <summary>True when a part this fast keeps its sound.</summary>
    public static bool KeepsSound(int factor) => factor <= MAX_SOUND_FACTOR;
}

/// <summary>What a save does to the sound to clean it up: hiss and hum taken down, loud and quiet evened out.</summary>
/// <param name="ReduceNoise">Takes steady background noise (fans, hiss, hum) down.</param>
/// <param name="EvenVolume">Brings quiet stretches up and loud ones down, so the whole is about as loud throughout.</param>
internal sealed record SoundCleanup(bool ReduceNoise = false, bool EvenVolume = false)
{
    public static SoundCleanup None { get; } = new();

    public bool IsEmpty => !ReduceNoise && !EvenVolume;
}

/// <summary>
/// One stretch of the result played at one speed: a kept range, or part of one, cut at the edges of the sped-up
/// ranges. Where it starts in the result is kept unrounded, so many short pieces add up without drifting.
/// </summary>
/// <param name="Source">The stretch, in source time.</param>
/// <param name="Factor">How many times faster it plays: 1 as recorded.</param>
/// <param name="ResultStartMs">Where it starts in the result, in milliseconds.</param>
internal readonly record struct KeptPiece(TimeRange Source, int Factor, double ResultStartMs)
{
    /// <summary>How long it lasts in the result.</summary>
    public double ResultLengthMs => Source.LengthMs / (double)Factor;

    public double ResultEndMs => ResultStartMs + ResultLengthMs;

    /// <summary>Where <paramref name="sourceMs"/> (inside it) falls in the result, unrounded.</summary>
    public double ToResult(long sourceMs) => ResultStartMs + ((sourceMs - Source.StartMs) / (double)Factor);
}
