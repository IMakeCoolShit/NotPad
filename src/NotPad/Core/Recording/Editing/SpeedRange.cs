using System.Globalization;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// A stretch of the recording (source time) played <paramref name="Factor"/> times as fast in the result: faster above
/// 1, slow motion below it.
/// </summary>
/// <param name="Range">Where, in source time; the parts of it that are cut simply play no part.</param>
/// <param name="Factor">How many times as fast: one of <see cref="SpeedRange.Factors"/>.</param>
/// <param name="Ramp">
/// True to glide into the new speed and out of it again (a speed ramp) rather than jump: the stretch's ends are played
/// in a few short steps between normal speed and <paramref name="Factor"/>, eased, as <see cref="Steps"/> lays out.
/// </param>
internal readonly record struct SpeedRange(TimeRange Range, double Factor, bool Ramp = false)
{
    /// <summary>
    /// The fastest the sound is kept at, its pitch unchanged: past this it is a chatter nobody can follow, so a part sped
    /// up more plays silent.
    /// </summary>
    public const double MAX_SOUND_FACTOR = 4;

    /// <summary>Slow motion: half as fast.</summary>
    public const double SLOW_MOTION = 0.5;

    /// <summary>How many speeds a ramp passes through on each side, eased from normal speed to the part's own.</summary>
    public const int RAMP_STEPS = 8;

    /// <summary>About how long, in the result, a ramp takes on each side.</summary>
    public const long RAMP_RESULT_MS = 600;

    internal const string NOT_A_FACTOR_MESSAGE = "A part can play at half speed (slow motion), or 1.5, 2, 4 or 8 times as fast.";

    private const string LABEL_FORMAT = "{0}x";

    /// <summary>The speeds offered: slow motion, and one and a half, two, four and eight times as fast.</summary>
    public static IReadOnlyList<double> Factors { get; } = [SLOW_MOTION, 1.5, 2, 4, 8];

    /// <summary>True when it plays slower than recorded.</summary>
    public bool IsSlow => Factor < 1;

    /// <summary>True when a part this fast keeps its sound.</summary>
    public static bool KeepsSound(double factor) => factor <= MAX_SOUND_FACTOR;

    /// <summary>True when <paramref name="factor"/> is one of <see cref="Factors"/>.</summary>
    public static bool IsOffered(double factor) => Factors.Any(offered => Math.Abs(offered - factor) < 1e-9);

    /// <summary>"0.5x", "1.5x", "4x": a speed in a few characters.</summary>
    public static string Label(double factor) =>
        string.Format(CultureInfo.CurrentCulture, LABEL_FORMAT, factor.ToString("0.##", CultureInfo.CurrentCulture));

    /// <summary>
    /// The stretch as it is played: one step at <see cref="Factor"/>, or for a ramp, <see cref="RAMP_STEPS"/> steps
    /// easing from normal speed into it at the start and as many easing back out at the end, around the part at full
    /// <see cref="Factor"/>. Each ramp takes about <see cref="RAMP_RESULT_MS"/> of the result, and never more than a
    /// quarter of the stretch.
    /// </summary>
    public IEnumerable<SpeedRange> Steps()
    {
        var length = Range.LengthMs;
        var rampSourceMs = !Ramp ? 0 : Math.Min(length / 4, (long)Math.Round(RAMP_RESULT_MS * (1 + Factor) / 2));
        var stepMs = rampSourceMs / RAMP_STEPS;
        if (stepMs <= 0)
        {
            yield return this with { Ramp = false };
            yield break;
        }

        var at = Range.StartMs;
        for (var step = 0; step < RAMP_STEPS; step++)
        {
            yield return new SpeedRange(new TimeRange(at, at + stepMs), RampFactor(step));
            at += stepMs;
        }

        var outStart = Range.EndMs - (stepMs * RAMP_STEPS);
        yield return new SpeedRange(new TimeRange(at, outStart), Factor);
        at = outStart;
        for (var step = RAMP_STEPS - 1; step >= 0; step--)
        {
            yield return new SpeedRange(new TimeRange(at, at + stepMs), RampFactor(step));
            at += stepMs;
        }
    }

    /// <summary>The speed of the ramp's step <paramref name="step"/> (0 nearest normal speed), eased between 1 and the factor.</summary>
    private double RampFactor(int step)
    {
        var amount = (step + 0.5) / (RAMP_STEPS + 0.5);
        var eased = amount * amount * (3 - (2 * amount));
        return Math.Round(1 + ((Factor - 1) * eased), 4);
    }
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
/// <param name="Factor">How many times as fast it plays: 1 as recorded, below 1 slower.</param>
/// <param name="ResultStartMs">Where it starts in the result, in milliseconds.</param>
internal readonly record struct KeptPiece(TimeRange Source, double Factor, double ResultStartMs)
{
    /// <summary>How long it lasts in the result.</summary>
    public double ResultLengthMs => Source.LengthMs / Factor;

    public double ResultEndMs => ResultStartMs + ResultLengthMs;

    /// <summary>Where <paramref name="sourceMs"/> (inside it) falls in the result, unrounded.</summary>
    public double ToResult(long sourceMs) => ResultStartMs + ((sourceMs - Source.StartMs) / Factor);
}
