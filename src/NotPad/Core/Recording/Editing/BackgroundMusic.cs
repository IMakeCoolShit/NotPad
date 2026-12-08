using System.Globalization;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Music played under the whole result, from the start: looped when it is shorter, cut off when it is longer, at its
/// own volume, with its own fades, and lowered while the recording's own sound is heard.
/// </summary>
/// <remarks>
/// Runs in result time, not source time: cuts, speed-ups and the order of the parts change what the music plays under,
/// never the music itself. The file is read where it is when saved and played; nothing is copied.
/// </remarks>
/// <param name="Path">The audio (or video) file the music comes from.</param>
/// <param name="Name">What the editor calls it: the file's name.</param>
/// <param name="LengthMs">How long the file plays, for looping.</param>
/// <param name="Volume">How loud, 0 to <see cref="MAX_VOLUME"/>: 1 as the file is.</param>
/// <param name="LowerUnderSpeech">True to duck the music while the recording's own sound is heard.</param>
/// <param name="FadeInMs">How long the music takes to come in at the start; 0 starts it at once.</param>
/// <param name="FadeOutMs">How long the music takes to go at the end; 0 stops it at once.</param>
internal sealed record BackgroundMusic(
    string Path,
    string Name,
    long LengthMs,
    double Volume = BackgroundMusic.DEFAULT_VOLUME,
    bool LowerUnderSpeech = true,
    long FadeInMs = BackgroundMusic.DEFAULT_FADE_MS,
    long FadeOutMs = BackgroundMusic.DEFAULT_FADE_MS)
{
    /// <summary>Music sits under the recording: loud enough to hear, quiet enough to talk over.</summary>
    public const double DEFAULT_VOLUME = 0.4;

    public const double MAX_VOLUME = 1;

    public const long DEFAULT_FADE_MS = 2_000;

    /// <summary>The longest a music fade can be asked for.</summary>
    public const long MAX_FADE_MS = 10_000;

    /// <summary>How much of its volume the music keeps while someone talks: about -10 dB.</summary>
    public const double DUCKED_LEVEL = 0.3;

    /// <summary>The shortest music file taken: anything shorter is a click, not music.</summary>
    public const long MIN_LENGTH_MS = 500;

    /// <summary>The sample rate and channels the music is mixed at, whatever the file has.</summary>
    internal const int MIX_SAMPLE_RATE = 48_000;

    /// <summary>
    /// Ducking: the recording's sound above this (about -34 dB) lowers the music, over <see cref="DUCK_ATTACK_MS"/>, and
    /// lets it back up over <see cref="DUCK_RELEASE_MS"/> once quiet again.
    /// </summary>
    internal const double DUCK_THRESHOLD = 0.02;

    internal const int DUCK_ATTACK_MS = 60;

    internal const int DUCK_RELEASE_MS = 600;

    internal const string TOO_SHORT_MESSAGE = "That file is too short to use as music.";

    internal const string NO_SOUND_MESSAGE = "That file has no sound to use as music.";

    /// <summary>The volume kept within what can be asked for.</summary>
    public double ClampedVolume => Math.Clamp(Volume, 0, MAX_VOLUME);

    /// <summary>True when the music plays more than once to fill a result <paramref name="resultDurationMs"/> long.</summary>
    public bool LoopsFor(long resultDurationMs) => LengthMs > 0 && resultDurationMs > LengthMs;

    /// <summary>Where in the file the music is at <paramref name="resultMs"/> of the result, looping.</summary>
    public double MusicMsAt(double resultMs) => LengthMs <= 0 ? 0 : ((resultMs % LengthMs) + LengthMs) % LengthMs;

    /// <summary>The fade in, cut short so the two fades never take more than the whole result.</summary>
    public long FadeInLengthMs(long resultDurationMs) => Math.Clamp(Math.Min(FadeInMs, resultDurationMs / 2), 0, MAX_FADE_MS);

    /// <summary>The fade out, cut short so the two fades never take more than the whole result.</summary>
    public long FadeOutLengthMs(long resultDurationMs) => Math.Clamp(Math.Min(FadeOutMs, resultDurationMs / 2), 0, MAX_FADE_MS);

    /// <summary>How loud the music plays at <paramref name="resultMs"/> before any ducking: its volume through its fades.</summary>
    public double GainAt(double resultMs, long resultDurationMs)
    {
        var gain = ClampedVolume;
        var fadeIn = FadeInLengthMs(resultDurationMs);
        if (fadeIn > 0 && resultMs < fadeIn)
        {
            gain *= Math.Clamp(resultMs / fadeIn, 0, 1);
        }

        var fadeOut = FadeOutLengthMs(resultDurationMs);
        if (fadeOut > 0 && resultMs > resultDurationMs - fadeOut)
        {
            gain *= Math.Clamp((resultDurationMs - resultMs) / fadeOut, 0, 1);
        }

        return gain;
    }

    /// <summary>
    /// The ffmpeg filters that make the looped music input exactly the result's length, at its volume, with its fades,
    /// in the format it is mixed at.
    /// </summary>
    internal string Filters(long resultDurationMs)
    {
        List<string> filters =
        [
            $"atrim=end={FfmpegProcess.Seconds(resultDurationMs)}",
            "asetpts=PTS-STARTPTS",
            string.Create(CultureInfo.InvariantCulture, $"aformat=sample_fmts=fltp:sample_rates={MIX_SAMPLE_RATE}:channel_layouts=stereo"),
            string.Create(CultureInfo.InvariantCulture, $"volume=volume={ClampedVolume:0.####}"),
        ];

        var fadeIn = FadeInLengthMs(resultDurationMs);
        if (fadeIn > 0)
        {
            filters.Add($"afade=t=in:st=0:d={FfmpegProcess.Seconds(fadeIn)}");
        }

        var fadeOut = FadeOutLengthMs(resultDurationMs);
        if (fadeOut > 0)
        {
            filters.Add($"afade=t=out:st={FfmpegProcess.Seconds(resultDurationMs - fadeOut)}:d={FfmpegProcess.Seconds(fadeOut)}");
        }

        return string.Join(',', filters);
    }

    /// <summary>
    /// The filter graph that mixes <paramref name="music"/> (ready, as <see cref="Filters"/> leaves it) under
    /// <paramref name="sound"/> into <paramref name="output"/>: ducked under it when asked, never louder than both.
    /// </summary>
    internal string MixGraph(string sound, string music, string output)
    {
        var format = string.Create(CultureInfo.InvariantCulture, $"aformat=sample_fmts=fltp:sample_rates={MIX_SAMPLE_RATE}:channel_layouts=stereo");
        if (!LowerUnderSpeech)
        {
            return $"{sound}{format}[mxs];[mxs]{music}amix=inputs=2:duration=first:dropout_transition=0:normalize=0{output}";
        }

        // The recording's sound is the side chain: while it is heard the music drops to about DUCKED_LEVEL.
        var ratio = string.Create(CultureInfo.InvariantCulture, $"{1 / DUCKED_LEVEL:0.##}");
        return $"{sound}{format},asplit=2[mxs][mxk];"
            + string.Create(
                CultureInfo.InvariantCulture,
                $"{music}[mxk]sidechaincompress=threshold={DUCK_THRESHOLD}:ratio={ratio}:attack={DUCK_ATTACK_MS}:release={DUCK_RELEASE_MS}:makeup=1[mxd];")
            + $"[mxs][mxd]amix=inputs=2:duration=first:dropout_transition=0:normalize=0{output}";
    }
}
