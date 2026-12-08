using System.Globalization;

namespace NotPad.Core.Recording.Editing;

/// <summary>A stretch of the recording (source time) whose sound plays louder or quieter.</summary>
/// <param name="Range">Where, in source time; the parts of it that are cut simply play no part.</param>
/// <param name="Gain">How loud against the recording: 1 as recorded, 0.5 half, 2 twice.</param>
internal readonly record struct VolumeRange(TimeRange Range, double Gain);

/// <summary>Which edge of a part a sound fade is on.</summary>
internal enum FadeEdge
{
    /// <summary>The sound rises from silence at the part's start.</summary>
    In,

    /// <summary>The sound falls to silence at the part's end.</summary>
    Out,
}

/// <summary>
/// A sound fade at one edge of a part: in at the part that starts at <paramref name="EdgeMs"/>, or out at the part
/// that ends there.
/// </summary>
/// <param name="EdgeMs">The part's start (a fade in) or end (a fade out), in source time.</param>
/// <param name="Edge">In or out.</param>
/// <param name="LengthMs">How long it takes, in source time.</param>
internal readonly record struct PartSoundFade(long EdgeMs, FadeEdge Edge, long LengthMs);

/// <summary>
/// The sound's shape over the edit: louder or quieter stretches and fades at the parts' edges, as one gain at every
/// moment. Playback multiplies the sound by <see cref="GainAt"/>; a save runs <see cref="VolumeFilter"/> on the joined
/// sound, the same shape in result time.
/// </summary>
internal static class SoundShaping
{
    /// <summary>The quietest a part can be made: silent.</summary>
    public const double MIN_GAIN = 0;

    /// <summary>The loudest a part can be made: four times (+12 dB); past that, any recording just distorts.</summary>
    public const double MAX_GAIN = 4;

    /// <summary>One step of Louder or Quieter: 3 dB, a change anyone can hear and nobody finds jarring.</summary>
    public const double STEP_DB = 3;

    /// <summary>The shortest sound fade: shorter is a click.</summary>
    public const long MIN_FADE_MS = 50;

    /// <summary>The longest sound fade.</summary>
    public const long MAX_FADE_MS = 10_000;

    /// <summary>The length a fade starts at when made with a button rather than dragged.</summary>
    public const long DEFAULT_FADE_MS = 1_000;

    /// <summary>A gain as decibels against the recording: 0 as recorded; silence is negative infinity.</summary>
    public static double ToDecibels(double gain) => gain <= 0 ? double.NegativeInfinity : 20 * Math.Log10(gain);

    /// <summary>A gain from decibels against the recording.</summary>
    public static double FromDecibels(double decibels) => Math.Pow(10, decibels / 20);

    /// <summary><paramref name="gain"/> within what can be asked for.</summary>
    public static double Clamp(double gain) => double.IsNaN(gain) ? 1 : Math.Clamp(gain, MIN_GAIN, MAX_GAIN);

    /// <summary>
    /// How loud <paramref name="sourceMs"/> plays in the result: its stretch's volume, times any fade it is in. 1 where
    /// nothing has been changed.
    /// </summary>
    public static double GainAt(EditDecisionList edits, double sourceMs)
    {
        var gain = edits.VolumeAt((long)Math.Floor(sourceMs));
        foreach (var fade in edits.PartFades)
        {
            if (fade.LengthMs <= 0)
            {
                continue;
            }

            if (fade.Edge == FadeEdge.In && sourceMs >= fade.EdgeMs && sourceMs < fade.EdgeMs + fade.LengthMs)
            {
                gain *= (sourceMs - fade.EdgeMs) / fade.LengthMs;
            }
            else if (fade.Edge == FadeEdge.Out && sourceMs < fade.EdgeMs && sourceMs >= fade.EdgeMs - fade.LengthMs)
            {
                gain *= (fade.EdgeMs - sourceMs) / fade.LengthMs;
            }
        }

        return gain;
    }

    /// <summary>True when the edit changes how loud anything plays.</summary>
    public static bool Shapes(EditDecisionList edits) => edits.Volumes.Count > 0 || edits.PartFades.Count > 0;

    /// <summary>
    /// A <c>volume</c> filter that shapes the joined sound as <see cref="GainAt"/> does, in result time: a product of
    /// one term per stretch made louder or quieter and per fade. Null when the edit changes no volume.
    /// </summary>
    public static string? VolumeFilter(EditDecisionList edits)
    {
        List<string> terms = [];
        foreach (var volume in edits.Volumes)
        {
            foreach (var shown in edits.InResult(volume.Range))
            {
                terms.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"if(gte(t,{Seconds(shown.StartMs)})*lt(t,{Seconds(shown.EndMs)}),{volume.Gain:0.######},1)"));
            }
        }

        foreach (var fade in edits.PartFades)
        {
            var source = fade.Edge == FadeEdge.In
                ? new TimeRange(fade.EdgeMs, fade.EdgeMs + fade.LengthMs)
                : new TimeRange(fade.EdgeMs - fade.LengthMs, fade.EdgeMs);
            var shown = edits.InResult(source);
            if (shown.Count == 0)
            {
                continue;
            }

            var from = Seconds(shown[0].StartMs);
            var to = Seconds(shown[^1].EndMs);
            var ramp = fade.Edge == FadeEdge.In ? $"(t-{from})/({to}-{from})" : $"({to}-t)/({to}-{from})";
            terms.Add($"if(gte(t,{from})*lt(t,{to}),{ramp},1)");
        }

        if (terms.Count == 0)
        {
            return null;
        }

        // Multiplied in halves (FfmpegExpression), so hundreds of stretches stay within ffmpeg's nesting limit.
        return $"volume=volume='{FfmpegExpression.Product(terms)}':eval=frame";
    }

    /// <summary>Multiplies float PCM by the gain at each sample, given the source moment of its first sample and how fast it plays.</summary>
    /// <param name="pcm">Interleaved 32-bit float samples.</param>
    /// <param name="channels">Samples per frame.</param>
    /// <param name="sampleRate">Frames per second of played time.</param>
    /// <param name="firstSourceMs">The source moment of the first frame.</param>
    /// <param name="rate">Source milliseconds per played millisecond.</param>
    /// <param name="gainAt">The gain at a source moment.</param>
    public static void Apply(Span<byte> pcm, int channels, int sampleRate, double firstSourceMs, double rate, Func<double, double> gainAt)
    {
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(pcm);
        var frames = samples.Length / channels;
        var msPerFrame = 1_000d / sampleRate * rate;
        for (var frame = 0; frame < frames; frame++)
        {
            var gain = (float)gainAt(firstSourceMs + (frame * msPerFrame));
            if (gain == 1f)
            {
                continue;
            }

            for (var channel = 0; channel < channels; channel++)
            {
                samples[(frame * channels) + channel] *= gain;
            }
        }
    }

    private static string Seconds(long ms) => FfmpegProcess.Seconds(ms);
}
