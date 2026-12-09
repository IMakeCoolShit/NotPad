using System.Globalization;
using System.Text.Json.Serialization;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Music played under the result: from the start to the end unless it was moved or its ends trimmed, looped when it is
/// shorter, cut off when it is longer, at its own volume, with its own fades, and lowered while the recording's own
/// sound is heard.
/// </summary>
/// <remarks>
/// Runs in result time, not source time: cuts, speed-ups and the order of the parts change what the music plays under,
/// never the music itself. The file is read where it is when saved and played; nothing is copied. Like a clip in any
/// major editor it can be moved along (<paramref name="AtResultMs"/>), and its ends trimmed (<paramref name="FromMs"/>,
/// <paramref name="PlayMs"/>); left at 0 they mean what music always meant: from the start of the file, under the whole
/// video, so an edit kept before music could be moved loads unchanged.
/// </remarks>
/// <param name="Path">The audio (or video) file the music comes from.</param>
/// <param name="Name">What the editor calls it: the file's name.</param>
/// <param name="LengthMs">How long the file plays, for looping.</param>
/// <param name="Volume">How loud, 0 to <see cref="MAX_VOLUME"/>: 1 as the file is.</param>
/// <param name="LowerUnderSpeech">True to duck the music while the recording's own sound is heard.</param>
/// <param name="FadeInMs">How long the music takes to come in at the start; 0 starts it at once.</param>
/// <param name="FadeOutMs">How long the music takes to go at the end; 0 stops it at once.</param>
/// <param name="AtResultMs">Where in the result it starts: 0 at the start of the video.</param>
/// <param name="FromMs">Where in the file it starts playing: 0 unless its start is trimmed.</param>
/// <param name="PlayMs">How long it plays: 0 for on to the end of the video.</param>
internal sealed record BackgroundMusic(
    string Path,
    string Name,
    long LengthMs,
    double Volume = BackgroundMusic.DEFAULT_VOLUME,
    bool LowerUnderSpeech = true,
    long FadeInMs = BackgroundMusic.DEFAULT_FADE_MS,
    long FadeOutMs = BackgroundMusic.DEFAULT_FADE_MS,
    long AtResultMs = 0,
    long FromMs = 0,
    long PlayMs = 0)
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

    /// <summary>True once it was moved or its ends trimmed: no longer simply under the whole video from the start.</summary>
    /// <remarks>Not written into a kept edit: it follows from the three it is made of.</remarks>
    [JsonIgnore]
    public bool IsPlacedOrTrimmed => AtResultMs != 0 || FromMs != 0 || PlayMs != 0;

    /// <summary>Where it starts in a result <paramref name="resultDurationMs"/> long.</summary>
    public long StartIn(long resultDurationMs) => Math.Clamp(AtResultMs, 0, Math.Max(0, resultDurationMs));

    /// <summary>Where it stops in a result <paramref name="resultDurationMs"/> long: where it was trimmed, else the end.</summary>
    public long EndIn(long resultDurationMs)
    {
        var start = StartIn(resultDurationMs);
        return PlayMs > 0 ? Math.Min(Math.Max(0, resultDurationMs), start + PlayMs) : Math.Max(start, resultDurationMs);
    }

    /// <summary>Where it plays in a result <paramref name="resultDurationMs"/> long.</summary>
    public TimeRange InResult(long resultDurationMs) => new(StartIn(resultDurationMs), EndIn(resultDurationMs));

    /// <summary>How long it plays in a result <paramref name="resultDurationMs"/> long.</summary>
    public long SpanIn(long resultDurationMs) => EndIn(resultDurationMs) - StartIn(resultDurationMs);

    /// <summary>True when the music plays more than once to fill its stretch of a result <paramref name="resultDurationMs"/> long.</summary>
    public bool LoopsFor(long resultDurationMs) => LengthMs > 0 && FromMs + SpanIn(resultDurationMs) > LengthMs;

    /// <summary>Where in the file the music is at <paramref name="resultMs"/> of the result, looping.</summary>
    public double MusicMsAt(double resultMs) =>
        LengthMs <= 0 ? 0 : (((FromMs + resultMs - AtResultMs) % LengthMs) + LengthMs) % LengthMs;

    /// <summary>The fade in, cut short so the two fades never take more than the music's stretch.</summary>
    public long FadeInLengthMs(long resultDurationMs) => Math.Clamp(Math.Min(FadeInMs, SpanIn(resultDurationMs) / 2), 0, MAX_FADE_MS);

    /// <summary>The fade out, cut short so the two fades never take more than the music's stretch.</summary>
    public long FadeOutLengthMs(long resultDurationMs) => Math.Clamp(Math.Min(FadeOutMs, SpanIn(resultDurationMs) / 2), 0, MAX_FADE_MS);

    /// <summary>
    /// How loud the music plays at <paramref name="resultMs"/> before any ducking: its volume through its fades, and
    /// silent before it starts and after it stops.
    /// </summary>
    public double GainAt(double resultMs, long resultDurationMs)
    {
        var start = StartIn(resultDurationMs);
        var end = EndIn(resultDurationMs);
        if (resultMs < start || resultMs > end)
        {
            return 0;
        }

        var gain = ClampedVolume;
        var fadeIn = FadeInLengthMs(resultDurationMs);
        if (fadeIn > 0 && resultMs < start + fadeIn)
        {
            gain *= Math.Clamp((resultMs - start) / fadeIn, 0, 1);
        }

        var fadeOut = FadeOutLengthMs(resultDurationMs);
        if (fadeOut > 0 && resultMs > end - fadeOut)
        {
            gain *= Math.Clamp((end - resultMs) / fadeOut, 0, 1);
        }

        return gain;
    }

    /// <summary>
    /// The music moved to start at <paramref name="atResultMs"/> of a result <paramref name="resultDurationMs"/> long,
    /// as long as it was: kept inside the video, and at least <see cref="MIN_LENGTH_MS"/> of it showing.
    /// </summary>
    public BackgroundMusic MovedTo(long atResultMs, long resultDurationMs)
    {
        var length = SpanIn(resultDurationMs);
        var latest = PlayMs > 0 ? resultDurationMs - Math.Min(length, resultDurationMs) : resultDurationMs - Math.Min(MIN_LENGTH_MS, resultDurationMs);
        return this with { AtResultMs = Math.Clamp(atResultMs, 0, Math.Max(0, latest)) };
    }

    /// <summary>
    /// The music playing from <paramref name="resultStartMs"/> to <paramref name="resultEndMs"/> of a result
    /// <paramref name="resultDurationMs"/> long: its start trimmed no earlier than the file's own start, its end anywhere
    /// in the video (it loops), never shorter than <see cref="MIN_LENGTH_MS"/>; the song stays where it was in time.
    /// Taken to the video's end it plays on to the end however long the video becomes.
    /// </summary>
    public BackgroundMusic TrimmedTo(long resultStartMs, long resultEndMs, long resultDurationMs)
    {
        var duration = Math.Max(0, resultDurationMs);
        var shortest = Math.Min(MIN_LENGTH_MS, duration);
        var oldStart = StartIn(duration);
        var fileStart = oldStart - FromMs;
        var earliest = Math.Max(0, fileStart);
        var start = Math.Clamp(resultStartMs, earliest, Math.Max(earliest, Math.Min(resultEndMs, duration) - shortest));
        var end = Math.Clamp(resultEndMs, Math.Min(start + shortest, duration), duration);
        var from = LengthMs > 0 ? (start - fileStart) % LengthMs : start - fileStart;
        return this with { AtResultMs = start, FromMs = from, PlayMs = end >= duration ? 0 : end - start };
    }

    /// <summary>
    /// The ffmpeg filters that make the looped music input exactly the result's length, at its volume, with its fades,
    /// in the format it is mixed at.
    /// </summary>
    internal string Filters(long resultDurationMs)
    {
        if (IsPlacedOrTrimmed)
        {
            return PlacedFilters(resultDurationMs);
        }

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
    /// <see cref="Filters"/> for music that was moved or trimmed: the looped file from <see cref="FromMs"/> for as long as
    /// it plays, faded at its own ends, then silence before it (<see cref="AtResultMs"/>) and after it, to the result's length.
    /// </summary>
    private string PlacedFilters(long resultDurationMs)
    {
        var start = StartIn(resultDurationMs);
        var span = SpanIn(resultDurationMs);
        List<string> filters =
        [
            $"atrim=start={FfmpegProcess.Seconds(FromMs)}:end={FfmpegProcess.Seconds(FromMs + span)}",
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
            filters.Add($"afade=t=out:st={FfmpegProcess.Seconds(span - fadeOut)}:d={FfmpegProcess.Seconds(fadeOut)}");
        }

        if (start > 0)
        {
            filters.Add(string.Create(CultureInfo.InvariantCulture, $"adelay=delays={start}:all=1"));
        }

        // Padded, not trimmed, to the result's length: an atrim after adelay would take the delay's silence away again.
        filters.Add($"apad=whole_dur={FfmpegProcess.Seconds(resultDurationMs)}");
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
