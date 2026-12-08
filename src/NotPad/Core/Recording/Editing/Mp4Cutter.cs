using System.Diagnostics;
using System.Globalization;
using System.Text;
using NotPad.Core.Capture;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Re-encodes the kept parts of an MP4 into a new one. Frame-accurate, unlike a stream copy (which can only start on
/// a keyframe, up to two seconds early); audio is kept and cut with the video.
/// </summary>
/// <remarks>
/// <para>
/// One filter graph trims each kept range of the video (and audio, when there is any) and concatenates them, so the
/// whole edit is a single ffmpeg run with one progress stream. The encoder is the one recording uses; a hardware
/// encoder that fails is retried once with libx264 before the cut is reported as failed. A quality other than
/// Balanced always uses libx264, whose quality number means the same on every machine.
/// </para>
/// <para>
/// The sound fades out over <see cref="FADE_MS"/> before every join and in after it (and at a trimmed start or end),
/// so a cut through a sound does not click; muted stretches are silenced after the parts are joined, in result time.
/// </para>
/// <para>
/// The picture's looks follow the join, in result time: each hidden area is blurred (a copy of the box, blurred and
/// laid back over it) or covered (<c>drawbox</c>) while it shows, then the crop, then the marks, then the close-ups
/// (<c>perspective</c>, its window worked out frame by frame, to a fraction of a pixel, from the frame count at a steady
/// <see cref="ZOOM_FPS"/>), then each caption. Marks and captions are drawn beforehand by
/// <see cref="PictureLooksPainter"/> as transparent pictures the size of the cropped frame and laid over it while they
/// show, so no font or text escaping is left to ffmpeg. The fades come last, picture and sound together.
/// </para>
/// <para>
/// A sped-up part is its own piece of the join: its picture retimed with <c>setpts</c> and its sound with
/// <c>atempo</c> (the pitch kept), up to <see cref="SpeedRange.MAX_SOUND_FACTOR"/> times; faster than that it is
/// silent. Its sound is padded or trimmed to the picture's exact length, so later parts stay in step. Cleaning the
/// sound up (<c>afftdn</c> for noise, <c>dynaudnorm</c> for an even volume) runs on the joined sound.
/// </para>
/// <para>
/// The result is checked by reading its boxes, not the exit code. A failed cut may leave a partial file at the
/// destination; the caller owns that path and deletes it.
/// </para>
/// </remarks>
internal sealed class Mp4Cutter(FfmpegCapabilities capabilities, ILogSink log)
{
    /// <summary>How long one cut may take before it is abandoned: a 600 s recording re-encodes far faster.</summary>
    private const int TIMEOUT_MINUTES = 30;

    /// <summary>The keyframe spacing assumed for hardware tuning: the recorder's two-second GOP at 30 fps.</summary>
    private const int TUNING_FPS = 30;

    /// <summary>The frame rate both sides of a transition are made, as xfade needs them alike.</summary>
    private const int TRANSITION_FPS = 30;
    private const long MICROSECONDS_PER_MILLISECOND = 1_000;

    /// <summary>How far the written length may stray from the edit's: AAC priming and frame rounding, nothing more.</summary>
    private const long MIN_DURATION_TOLERANCE_MS = 200;
    private const double DURATION_TOLERANCE_RATIO = 0.05;

    /// <summary>How long the sound fades either side of a join: long enough to stop a click, too short to hear.</summary>
    internal const long FADE_MS = 20;

    /// <summary>A hidden area smaller than this, in pixels, is covered rather than blurred: there is nothing to blur.</summary>
    internal const int MIN_BLUR_PIXELS = 8;

    internal const string VOICE_MISSING_FORMAT = "The voice-over “{0}” is no longer where it was. Add it again, or take it away, to save.";

    /// <summary>The sample rate voice-overs are mixed at, whatever their files have.</summary>
    private const int VOICE_SAMPLE_RATE = 48_000;

    internal const string MUSIC_MISSING_FORMAT = "The music “{0}” is no longer where it was. Add it again, or take it away, to save.";

    internal const string NO_PICTURE_SIZE_MESSAGE = "The video's picture size could not be read, so its picture cannot be changed.";

    /// <summary>The blur's reach against the picture's height: twenty pixels on a 1080-line picture.</summary>
    private const int BLUR_HEIGHT_DIVISOR = 54;
    private const int MIN_BLUR_RADIUS = 4;

    /// <summary>A card's background: its blur against the picture's height (and without a size), how dark, and the plain fill.</summary>
    private const int CARD_BLUR_HEIGHT_DIVISOR = 45;
    private const int CARD_BLUR_RADIUS = 12;
    private const string CARD_SHADE = "0.55";
    private const string CARD_COLOR = "0x242935";
    private const string CARD_VIGNETTE = "PI/4";
    private const string CAPTION_FOLDER = "notpad-captions";
    private const string CAPTION_FILE_FORMAT = "caption-{0}.png";
    private const string MARK_FILE_FORMAT = "mark-{0}.png";

    /// <summary>The frame rate a close-up is worked out at: the recorder's own.</summary>
    internal const int ZOOM_FPS = 30;

    /// <summary>How a close-up is sampled: smoothly between pixels, worked out again for every frame.</summary>
    private const string ZOOM_SAMPLING = ":interpolation=cubic:sense=source:eval=frame";

    /// <summary>Takes steady background noise down by up to 12 dB, the noise floor guessed at -25 dB: hiss and fans, not speech.</summary>
    internal const string NOISE_FILTER = "afftdn=nr=12:nf=-25";

    /// <summary>Evens the loudness out over a few seconds at a time, so a quiet voice comes up and a loud one comes down.</summary>
    internal const string EVEN_VOLUME_FILTER = "dynaudnorm=f=150:g=9:m=20:p=0.9";

    /// <summary>One <c>atempo</c> doubles at most, in older ffmpeg builds: faster is done in steps of two.</summary>
    private const double ATEMPO_STEP = 2;

    // A command line longer than Windows allows (32,767 characters, the program's path included) does not start at
    // all; a rich edit (many captions, eased speeds, a following crop) gets there, so its filter graph goes in a file.
    internal const int MAX_COMMAND_CHARS = 30_000;
    internal const string FILTER_GRAPH_OPTION = "-filter_complex";

    // ffmpeg 7 and later read an option's value from a file with a leading slash; older ones only know the script option.
    internal const string GRAPH_FILE_OPTION = "-/filter_complex";
    internal const string OLD_GRAPH_FILE_OPTION = "-filter_complex_script";
    private const string UNRECOGNIZED_OPTION = "Unrecognized option";
    private const string GRAPH_FILE_FORMAT = "graph-{0:N}.txt";

    /// <summary>Writes the kept ranges of <paramref name="sourcePath"/> to <paramref name="destinationPath"/> (an MP4, whatever its extension).</summary>
    public async Task<Mp4CutResult> CutAsync(
        string ffmpegPath,
        string sourcePath,
        EditDecisionList edits,
        VideoSaveOptions options,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (!edits.IsSavable)
        {
            return Mp4CutResult.Failed(Mp4CutFailure.NothingToSave, edits.WhyNotSavable);
        }

        if (edits.Music is { } music && !options.WithoutSound && !File.Exists(music.Path))
        {
            return Mp4CutResult.Failed(Mp4CutFailure.FileError, string.Format(CultureInfo.CurrentCulture, MUSIC_MISSING_FORMAT, music.Name));
        }

        if (!options.WithoutSound && !options.IsGif && edits.Voices.FirstOrDefault(voice => !File.Exists(voice.Path)) is { } gone)
        {
            return Mp4CutResult.Failed(Mp4CutFailure.FileError, string.Format(CultureInfo.CurrentCulture, VOICE_MISSING_FORMAT, gone.Name));
        }

        var clock = Stopwatch.StartNew();
        try
        {
            var info = await Mp4Probe.ProbeAsync(ffmpegPath, sourcePath, log, cancellationToken);
            var probed = await capabilities.GetEncoderAsync(ffmpegPath, cancellationToken);
            var encoder = options.Quality != SaveQuality.Balanced ? FfmpegArgumentsBuilder.LIBX264
                : info is { Width: { } width, Height: { } height }
                ? FfmpegArgumentsBuilder.ChooseEncoderForRegion(probed, new CaptureRegion(0, 0, width, height))
                : probed;
            if (NeedsPictureSize(edits.Looks) && info is not { Width: > 0, Height: > 0 })
            {
                return Mp4CutResult.Failed(Mp4CutFailure.FfmpegFailed, NO_PICTURE_SIZE_MESSAGE);
            }

            var captionFolder = edits.Looks.Captions.Count > 0 || edits.Looks.Marks.Count > 0
                ? Path.Combine(Path.GetTempPath(), CAPTION_FOLDER, Guid.NewGuid().ToString("N"))
                : null;
            Mp4CutResult result;
            try
            {
                var (captions, marks) = captionFolder == null ? ([], []) : await WriteOverlaysAsync(edits, info, options, captionFolder, cancellationToken);
                var cut = new CutJob(ffmpegPath, sourcePath, edits, options, info, destinationPath, progress, captions, marks);

                result = await RunAsync(cut, encoder, cancellationToken);
                if (result.Failure == Mp4CutFailure.FfmpegFailed && encoder != FfmpegArgumentsBuilder.LIBX264)
                {
                    // The fallback stays with this cut: a hardware encoder can fail one file (its size, its sessions in use)
                    // and still be right for recording, so the shared encoder choice is left alone.
                    log.Warn($"Mp4Cutter - hardware encode failed, retrying in software. Encoder={encoder}");
                    encoder = FfmpegArgumentsBuilder.LIBX264;
                    result = await RunAsync(cut, encoder, cancellationToken);
                }
            }
            finally
            {
                DeleteCaptions(captionFolder);
            }

            log.Info(
                $"Mp4Cutter - Cut - Ranges={edits.Kept.Count} ResultMs={edits.ResultDurationMs} Encoder={encoder} "
                + $"Audio={info.HasAudio} Muted={edits.Muted.Count} Hidden={edits.Looks.Hidden.Count} Cropped={edits.Looks.Crop != null} "
                + $"Captions={edits.Looks.Captions.Count} Marks={edits.Looks.Marks.Count} Zooms={edits.Looks.Zooms.Count} SpedUp={edits.SpedUp.Count} "
                + $"ReduceNoise={edits.Sound.ReduceNoise} EvenVolume={edits.Sound.EvenVolume} "
                + $"FadeIn={edits.Looks.FadeIn} FadeOut={edits.Looks.FadeOut} Music={edits.Music != null} Quality={options.Quality} Size={options.Size} WithoutSound={options.WithoutSound} "
                + $"Outcome={result.Failure} ElapsedMs={(long)clock.Elapsed.TotalMilliseconds}");
            return result;
        }
        catch (OperationCanceledException)
        {
            return Mp4CutResult.Failed(Mp4CutFailure.Cancelled, null);
        }
    }

    /// <summary>The ffmpeg arguments for a cut, exposed for tests (no process started).</summary>
    /// <param name="sourceHeight">The source picture's height, which a smaller size is measured against; null keeps the size.</param>
    internal static IReadOnlyList<string> BuildArguments(
        string sourcePath,
        EditDecisionList edits,
        bool hasAudio,
        string encoder,
        string destinationPath,
        VideoSaveOptions? options = null,
        int? sourceHeight = null,
        int? sourceWidth = null,
        IReadOnlyList<string>? captionImages = null,
        IReadOnlyList<string>? markImages = null)
    {
        var choices = options ?? VideoSaveOptions.Default;
        var withAudio = hasAudio && !choices.WithoutSound && !choices.IsGif;

        // With music the recording's own sound is mixed under it, so its chain ends one step short of the output.
        var music = choices.WithoutSound || choices.IsGif ? null : edits.Music;
        IReadOnlyList<VoiceOver> voices = choices.WithoutSound || choices.IsGif ? [] : [.. edits.Voices.Where(voice => voice.AtResultMs < edits.ResultDurationMs)];
        var soundLabel = music != null || voices.Count > 0 ? "[as]" : "[a]";
        StringBuilder graph = new();
        StringBuilder concatInputs = new();
        for (var index = 0; index < edits.Pieces.Count; index++)
        {
            var piece = edits.Pieces[index];
            var range = piece.Source;
            var start = FfmpegProcess.Seconds(range.StartMs);
            var end = FfmpegProcess.Seconds(range.EndMs);
            var retime = piece.Factor == 1
                ? "PTS-STARTPTS"
                : string.Create(CultureInfo.InvariantCulture, $"(PTS-STARTPTS)/{piece.Factor}");
            graph.Append(CultureInfo.InvariantCulture, $"[0:v]trim=start={start}:end={end},setpts={retime}[v{index}];");
            concatInputs.Append(CultureInfo.InvariantCulture, $"[v{index}]");
            if (withAudio)
            {
                graph.Append(CultureInfo.InvariantCulture, $"[0:a]atrim=start={start}:end={end},asetpts=PTS-STARTPTS")
                    .Append(Retime(piece))
                    .Append(Fades(piece, edits))
                    .Append(CultureInfo.InvariantCulture, $"[a{index}];");
                concatInputs.Append(CultureInfo.InvariantCulture, $"[a{index}]");
            }
        }

        // One concat even for one range keeps a single code path; the pad makes odd sizes legal for H.264.
        var audioAfter = withAudio ? AudioAfterJoin(edits) : [];
        var audio = withAudio ? 1 : 0;
        if (edits.Transitions.Count > 0)
        {
            AppendTransitions(graph, edits, withAudio, audioAfter.Count > 0 ? "[ac]" : soundLabel);
        }
        else
        {
            graph.Append(concatInputs)
                .Append(CultureInfo.InvariantCulture, $"concat=n={edits.Pieces.Count}:v=1:a={audio}[vc]")
                .Append(!withAudio ? string.Empty : audioAfter.Count > 0 ? "[ac]" : soundLabel);
        }

        if (audioAfter.Count > 0)
        {
            graph.Append(";[ac]").AppendJoin(',', audioAfter).Append(soundLabel);
        }

        var captions = captionImages ?? [];
        var marks = markImages ?? [];
        // What is said: the recording's own sound and the voice-overs over it, which the music is lowered under.
        var speech = withAudio ? soundLabel : null;
        if (voices.Count > 0)
        {
            var firstVoice = 1 + captions.Count + marks.Count + (music != null ? 1 : 0);
            speech = AppendVoices(graph, voices, firstVoice, edits.ResultDurationMs, speech);
        }

        if (music != null)
        {
            // The music is the input after every picture; looped by -stream_loop, then cut to the result's length.
            var input = 1 + captions.Count + marks.Count;
            var musicLabel = speech != null ? "[mus]" : "[a]";
            graph.Append(CultureInfo.InvariantCulture, $";[{input}:a]").Append(music.Filters(edits.ResultDurationMs)).Append(musicLabel);
            if (speech != null)
            {
                graph.Append(';').Append(music.MixGraph(speech, musicLabel, "[a]"));
            }
        }
        else if (voices.Count > 0)
        {
            graph.Append(';').Append(speech).Append("anull[a]");
        }

        var picture = AppendLooks(graph, edits, sourceWidth, sourceHeight, captions.Count, marks.Count, choices);
        var shownHeight = edits.Looks.Crop is { } crop && sourceWidth is > 0 && sourceHeight is > 0
            ? crop.ToPixels(sourceWidth.Value, sourceHeight.Value, even: true).Height
            : sourceHeight;
        graph.Append(';').Append(picture);
        if (choices.Canvas == null && choices.TargetHeight(shownHeight) is { } targetHeight)
        {
            graph.Append(CultureInfo.InvariantCulture, $"scale=-2:{targetHeight},");
        }

        graph.Append(FfmpegArgumentsBuilder.EVEN_DIMENSIONS_FILTER).Append("[v]");
        if (choices.IsGif)
        {
            // One palette made for the whole result, then used with light dithering: clean flat colours for screens.
            var edge = VideoSaveOptions.GIF_MAX_EDGE.ToString(CultureInfo.InvariantCulture);
            graph.Append(CultureInfo.InvariantCulture, $";[v]fps={VideoSaveOptions.GIF_FPS},")
                .Append($"scale='if(gte(iw,ih),min({edge},iw),-2)':'if(gte(iw,ih),-2,min({edge},ih))':flags=lanczos,")
                .Append("split=2[gs][gp];[gp]palettegen=stats_mode=diff[gpal];[gs][gpal]paletteuse=dither=bayer:bayer_scale=4[g]");
        }

        List<string> inputs = ["-y", "-i", sourcePath];
        // An animated caption or mark is a stream of its still picture, so each frame can be faded, moved or scaled.
        var motions = edits.Looks.Captions.Take(captions.Count).Select(caption => caption.Motion)
            .Concat(edits.Looks.Marks.Take(marks.Count).Select(mark => mark.Motion)).ToList();
        var images = captions.Concat(marks).ToList();
        for (var index = 0; index < images.Count; index++)
        {
            if (index < motions.Count && !motions[index].IsNone)
            {
                inputs.AddRange(["-loop", "1", "-framerate", TRANSITION_FPS.ToString(CultureInfo.InvariantCulture), "-t", FfmpegProcess.Seconds(edits.ResultDurationMs)]);
            }

            inputs.AddRange(["-i", images[index]]);
        }

        if (music != null)
        {
            inputs.AddRange(["-stream_loop", "-1", "-i", music.Path]);
        }

        foreach (var voice in voices)
        {
            inputs.AddRange(["-i", voice.Path]);
        }

        var anySound = withAudio || music != null || voices.Count > 0;

        if (choices.IsGif)
        {
            return [.. FfmpegProcess.Quiet([.. inputs, "-filter_complex", graph.ToString(), "-map", "[g]", "-an", "-loop", "0",
                "-progress", "pipe:1", "-nostats", "-f", "gif", destinationPath])];
        }

        List<string> arguments = [.. FfmpegProcess.Quiet([.. inputs, "-filter_complex", graph.ToString(), "-map", "[v]"])];
        if (anySound)
        {
            arguments.AddRange(["-map", "[a]"]);
        }

        arguments.AddRange(["-c:v", encoder]);
        arguments.AddRange(encoder == FfmpegArgumentsBuilder.LIBX264
            ? ["-preset", choices.Quality == SaveQuality.Best ? VideoSaveOptions.BEST_PRESET : FfmpegArgumentsBuilder.SOFTWARE_PRESET, "-crf", choices.Crf]
            : FfmpegArgumentsBuilder.EncoderTuning(encoder, TUNING_FPS));
        arguments.AddRange(["-pix_fmt", FfmpegArgumentsBuilder.PixelFormat(encoder)]);
        if (anySound)
        {
            arguments.AddRange(["-c:a", FfmpegArgumentsBuilder.AUDIO_CODEC, "-b:a", FfmpegArgumentsBuilder.AUDIO_BITRATE]);
        }
        else if (hasAudio)
        {
            arguments.Add("-an");
        }

        arguments.AddRange(["-movflags", "+faststart", "-progress", "pipe:1", "-nostats", "-f", "mp4", destinationPath]);
        return arguments;
    }

    /// <summary>
    /// The voice-overs (inputs from <paramref name="firstInput"/> on), each at its volume from its moment of the result,
    /// together the result's length; mixed over <paramref name="sound"/> when there is one. Returns the label of what is
    /// said.
    /// </summary>
    private static string AppendVoices(StringBuilder graph, IReadOnlyList<VoiceOver> voices, int firstInput, long resultDurationMs, string? sound)
    {
        var format = string.Create(CultureInfo.InvariantCulture, $"aformat=sample_fmts=fltp:sample_rates={VOICE_SAMPLE_RATE}:channel_layouts=stereo");
        for (var index = 0; index < voices.Count; index++)
        {
            var voice = voices[index];
            graph.Append(CultureInfo.InvariantCulture, $";[{firstInput + index}:a]{VoiceTrim(voice)}{format},volume=volume={voice.ClampedVolume:0.####},")
                .Append(CultureInfo.InvariantCulture, $"adelay=delays={voice.AtResultMs}:all=1,apad[vo{index}]");
        }

        graph.Append(';');
        for (var index = 0; index < voices.Count; index++)
        {
            graph.Append(CultureInfo.InvariantCulture, $"[vo{index}]");
        }

        graph.Append(voices.Count > 1
                ? string.Create(CultureInfo.InvariantCulture, $"amix=inputs={voices.Count}:duration=first:dropout_transition=0:normalize=0,")
                : string.Empty)
            .Append(CultureInfo.InvariantCulture, $"atrim=end={FfmpegProcess.Seconds(resultDurationMs)},asetpts=PTS-STARTPTS[vox]");
        if (sound == null)
        {
            return "[vox]";
        }

        graph.Append(';').Append(sound).Append(format).Append("[vsp];[vsp][vox]amix=inputs=2:duration=first:dropout_transition=0:normalize=0[spk]");
        return "[spk]";
    }

    /// <summary>The part of a voice-over's file it plays, its ends trimmed: <c>atrim</c> and a fresh clock, before anything else.</summary>
    internal static string VoiceTrim(VoiceOver voice) => string.Create(
        CultureInfo.InvariantCulture,
        $"atrim=start={FfmpegProcess.Seconds(voice.FromMs)}:end={FfmpegProcess.Seconds(voice.FromMs + voice.LengthMs)},asetpts=PTS-STARTPTS,");

    /// <summary>
    /// Joins the pieces with the edit's transitions: the pieces between two transitions are concatenated as before, each
    /// such group made one frame rate and time base, then every group is blended into the result so far with
    /// <c>xfade</c> at its place in the result (and the sound with <c>acrossfade</c>), ending in <c>[vc]</c> and
    /// <paramref name="audioLabel"/>.
    /// </summary>
    private static void AppendTransitions(StringBuilder graph, EditDecisionList edits, bool withAudio, string audioLabel)
    {
        List<(int First, int Count, JoinTransition? Into)> groups = [];
        for (var index = 0; index < edits.Pieces.Count; index++)
        {
            var transition = edits.TransitionAt(edits.Pieces[index].Source.StartMs);
            if (groups.Count == 0 || transition != null)
            {
                groups.Add((index, 1, transition));
            }
            else
            {
                groups[^1] = groups[^1] with { Count = groups[^1].Count + 1 };
            }
        }

        var audio = withAudio ? 1 : 0;
        for (var group = 0; group < groups.Count; group++)
        {
            var (first, count, _) = groups[group];
            for (var index = first; index < first + count; index++)
            {
                graph.Append(CultureInfo.InvariantCulture, $"[v{index}]");
                if (withAudio)
                {
                    graph.Append(CultureInfo.InvariantCulture, $"[a{index}]");
                }
            }

            graph.Append(CultureInfo.InvariantCulture, $"concat=n={count}:v=1:a={audio}[gc{group}]")
                .Append(withAudio ? string.Create(CultureInfo.InvariantCulture, $"[ga{group}]") : string.Empty)
                .Append(CultureInfo.InvariantCulture, $";[gc{group}]fps={TRANSITION_FPS},settb=AVTB,format=yuv420p[gv{group}];");
        }

        var video = "[gv0]";
        var sound = "[ga0]";
        for (var group = 1; group < groups.Count; group++)
        {
            var transition = groups[group].Into!.Value;
            var length = FfmpegProcess.Seconds(transition.LengthMs);
            var offset = FfmpegProcess.Seconds((long)Math.Round(edits.Pieces[groups[group].First].ResultStartMs));
            var last = group == groups.Count - 1;
            var videoOut = last ? "[vc]" : string.Create(CultureInfo.InvariantCulture, $"[xv{group}]");
            graph.Append(CultureInfo.InvariantCulture, $"{video}[gv{group}]xfade=transition={JoinTransition.FfmpegName(transition.Kind)}:duration={length}:offset={offset}{videoOut};");
            video = videoOut;
            if (withAudio)
            {
                var soundOut = last ? audioLabel : string.Create(CultureInfo.InvariantCulture, $"[xa{group}]");
                graph.Append(CultureInfo.InvariantCulture, $"{sound}[ga{group}]acrossfade=d={length}{soundOut};");
                sound = soundOut;
            }
        }

        // The caller goes on from here as after a concat, which ends without a separator.
        graph.Length--;
    }

    /// <summary>
    /// The fades on one piece's sound where it meets a cut: in at the start of a run unless the result opens on the
    /// recording's start, out at the end of one unless the result closes on the recording's end; a change of speed
    /// inside a run is not a join. Each is at
    /// most half the piece, so a very short piece still fades both ways.
    /// </summary>
    private static string Fades(KeptPiece piece, EditDecisionList edits)
    {
        var lengthMs = (long)Math.Round(piece.ResultLengthMs);
        var fadeMs = Math.Min(FADE_MS, lengthMs / 2);
        if (fadeMs <= 0)
        {
            return string.Empty;
        }

        StringBuilder fades = new();
        var length = FfmpegProcess.Seconds(fadeMs);
        var range = piece.Source;
        var runs = edits.Runs;
        if (runs.Any(run => run.StartMs == range.StartMs) && !(range.StartMs == 0 && runs[0].StartMs == 0))
        {
            fades.Append(CultureInfo.InvariantCulture, $",afade=t=in:st=0:d={length}");
        }

        if (runs.Any(run => run.EndMs == range.EndMs) && !(range.EndMs == edits.SourceDurationMs && runs[^1].EndMs == range.EndMs))
        {
            fades.Append(CultureInfo.InvariantCulture, $",afade=t=out:st={FfmpegProcess.Seconds(lengthMs - fadeMs)}:d={length}");
        }

        return fades.ToString();
    }

    /// <summary>
    /// A sped-up piece's sound: faster with its pitch kept, silent past <see cref="SpeedRange.MAX_SOUND_FACTOR"/>, and
    /// made exactly as long as its picture. Nothing for a piece at normal speed.
    /// </summary>
    private static string Retime(KeptPiece piece)
    {
        if (piece.Factor == 1)
        {
            return string.Empty;
        }

        var length = FfmpegProcess.Seconds((long)Math.Round(piece.ResultLengthMs));
        StringBuilder filters = new(",");
        filters.Append(AtempoChain(piece.Factor));
        if (!SpeedRange.KeepsSound(piece.Factor))
        {
            filters.Append(",volume=volume=0");
        }

        filters.Append(CultureInfo.InvariantCulture, $",apad=whole_dur={length},atrim=end={length}");
        return filters.ToString();
    }

    /// <summary><c>atempo</c> steps that together play <paramref name="speed"/> times faster, each within what one can do.</summary>
    internal static string AtempoChain(double speed)
    {
        List<string> steps = [];
        var left = speed;
        while (left > ATEMPO_STEP + 1e-9)
        {
            steps.Add(string.Create(CultureInfo.InvariantCulture, $"atempo={ATEMPO_STEP}"));
            left /= ATEMPO_STEP;
        }

        while (left < (1 / ATEMPO_STEP) - 1e-9)
        {
            steps.Add(string.Create(CultureInfo.InvariantCulture, $"atempo={1 / ATEMPO_STEP}"));
            left *= ATEMPO_STEP;
        }

        if (Math.Abs(left - 1) > 1e-9)
        {
            steps.Add(string.Create(CultureInfo.InvariantCulture, $"atempo={left}"));
        }

        return string.Join(',', steps);
    }

    /// <summary>The filters that clean the sound up as <paramref name="sound"/> asks: noise first, then the volume evened.</summary>
    internal static IEnumerable<string> CleanupFilters(SoundCleanup sound)
    {
        if (sound.ReduceNoise)
        {
            yield return NOISE_FILTER;
        }

        if (sound.EvenVolume)
        {
            yield return EVEN_VOLUME_FILTER;
        }
    }

    /// <summary>
    /// What the joined sound goes through: the clean-up asked for, silence over the muted stretches, then the fades in
    /// and out.
    /// </summary>
    private static List<string> AudioAfterJoin(EditDecisionList edits)
    {
        List<string> filters = [.. CleanupFilters(edits.Sound)];

        var muted = edits.MutedInResult();
        if (muted.Count > 0)
        {
            filters.Add($"volume=volume=0:enable='{Enable(muted)}'");
        }

        if (SoundShaping.VolumeFilter(edits) is { } shaping)
        {
            filters.Add(shaping);
        }

        var fadeMs = PictureLooks.FadeLengthMs(edits.ResultDurationMs, edits.Looks.FadeMs);
        if (fadeMs > 0 && edits.Looks.FadeIn)
        {
            filters.Add($"afade=t=in:st=0:d={FfmpegProcess.Seconds(fadeMs)}");
        }

        if (fadeMs > 0 && edits.Looks.FadeOut)
        {
            filters.Add($"afade=t=out:st={FfmpegProcess.Seconds(edits.ResultDurationMs - fadeMs)}:d={FfmpegProcess.Seconds(fadeMs)}");
        }

        return filters;
    }

    /// <summary>
    /// The picture's looks, after the join: hidden areas, the crop, the marks (inputs after the captions), the
    /// close-ups, captions (inputs 1, 2… in order), then the fades. Returns the label of the picture they leave,
    /// <c>[vc]</c> itself when there are none.
    /// </summary>
    private static string AppendLooks(
        StringBuilder graph, EditDecisionList edits, int? sourceWidth, int? sourceHeight, int captionImages, int markImages, VideoSaveOptions choices)
    {
        var looks = edits.Looks;
        var picture = "[vc]";
        var step = 0;
        string Next() => string.Create(CultureInfo.InvariantCulture, $"[p{step++}]");

        if (edits.SpedUp.Count > 0)
        {
            // A part played faster or slower comes out at another frame rate (twice as fast, twice as many frames a
            // second): one steady rate, frames picked evenly, so a player does not stutter between the two.
            var steady = Next();
            graph.Append(';').Append(picture).Append(CultureInfo.InvariantCulture, $"fps={ZOOM_FPS}").Append(steady);
            picture = steady;
        }

        if (sourceWidth is > 0 && sourceHeight is > 0)
        {
            var (width, height) = (sourceWidth.Value, sourceHeight.Value);
            for (var index = 0; index < looks.Hidden.Count; index++)
            {
                var area = looks.Hidden[index];
                var shown = edits.InResult(area.Shown);
                if (shown.Count == 0)
                {
                    continue;
                }

                var (x, y, w, h) = area.Area.ToPixels(width, height, even: true);
                var enable = Enable(shown);
                var next = Next();
                graph.Append(';').Append(picture);
                if (area.Style == HideStyle.Solid || Math.Min(w, h) < MIN_BLUR_PIXELS)
                {
                    graph.Append(CultureInfo.InvariantCulture, $"drawbox=x={x}:y={y}:w={w}:h={h}:color=black:t=fill:enable='{enable}'{next}");
                }
                else
                {
                    var luma = Math.Max(1, Math.Min((Math.Min(w, h) / 2) - 1, Math.Max(MIN_BLUR_RADIUS, height / BLUR_HEIGHT_DIVISOR)));
                    var chroma = Math.Max(1, Math.Min(luma, (Math.Min(w, h) / 4) - 1));
                    graph.Append(CultureInfo.InvariantCulture, $"split=2[hb{index}][hs{index}];[hs{index}]crop={w}:{h}:{x}:{y},")
                        .Append(CultureInfo.InvariantCulture, $"boxblur=luma_radius={luma}:luma_power=3:chroma_radius={chroma}:chroma_power=3[hz{index}];")
                        .Append(CultureInfo.InvariantCulture, $"[hb{index}][hz{index}]overlay={x}:{y}:enable='{enable}'{next}");
                }

                picture = next;
            }

            if (looks.Crop is { } crop)
            {
                var (x, y, w, h) = crop.ToPixels(width, height, even: true);
                var next = Next();
                graph.Append(';').Append(picture).Append(CultureInfo.InvariantCulture, $"crop={w}:{h}:{x}:{y}{next}");
                picture = next;
            }

            for (var index = 0; index < Math.Min(markImages, looks.Marks.Count); index++)
            {
                var shown = edits.InResult(looks.Marks[index].Shown);
                if (shown.Count == 0)
                {
                    continue;
                }

                var mark = looks.Marks[index];
                var region = looks.Crop ?? PictureRect.Whole;
                var centre = (((mark.Area.X + (mark.Area.Width / 2)) - region.X) / region.Width, ((mark.Area.Y + (mark.Area.Height / 2)) - region.Y) / region.Height);
                picture = AppendOverlay(graph, picture, captionImages + index + 1, mark.Motion, shown, centre, Next);
            }

            if (ZoomFilter(edits) is { } zoom)
            {
                var next = Next();
                graph.Append(';').Append(picture).Append(zoom).Append(next);
                picture = next;
            }
        }

        // Made for a shape, the picture is fitted (or followed) into it first, and the words are laid out for the shape
        // itself: a phone's captions are a phone's size, not a wide picture's shrunk into the middle.
        var wordFrame = sourceWidth is > 0 && sourceHeight is > 0
            ? PictureLooksPainter.CroppedSize(sourceWidth.Value, sourceHeight.Value, looks, even: true)
            : ((int Width, int Height)?)null;
        if (choices.Canvas is { } canvas)
        {
            var shaped = Next();
            graph.Append(';').Append(picture).Append(ShapeFilter(edits, canvas, wordFrame, choices.FillFrame)).Append(shaped);
            picture = shaped;
            wordFrame = canvas;
        }

        // Cards' backgrounds first, under every caption's words, as the preview draws them.
        for (var index = 0; index < Math.Min(captionImages, looks.Captions.Count); index++)
        {
            if (looks.Captions[index] is { IsCard: true } card && edits.InResult(card.Shown) is { Count: > 0 } shown)
            {
                picture = AppendCardBackground(graph, picture, card.Card, shown, edits.ResultDurationMs, wordFrame, index, Next);
            }
        }

        for (var index = 0; index < Math.Min(captionImages, looks.Captions.Count); index++)
        {
            var shown = edits.InResult(looks.Captions[index].Shown);
            if (shown.Count == 0)
            {
                continue;
            }

            var caption = looks.Captions[index];
            var frame = wordFrame ?? (Width: 0, Height: 0);
            var centre = frame.Width > 0
                ? PictureLooksPainter.MotionCentre(caption, frame.Width, frame.Height)
                : LookMotion.CentreOf(caption.IsCard ? CaptionPlacement.Middle : caption.Placement);
            picture = AppendOverlay(graph, picture, index + 1, caption.Motion, shown, centre, Next);
        }

        var fadeMs = PictureLooks.FadeLengthMs(edits.ResultDurationMs, edits.Looks.FadeMs);
        if (fadeMs > 0 && (looks.FadeIn || looks.FadeOut))
        {
            List<string> fades = [];
            if (looks.FadeIn)
            {
                fades.Add($"fade=t=in:st=0:d={FfmpegProcess.Seconds(fadeMs)}");
            }

            if (looks.FadeOut)
            {
                fades.Add($"fade=t=out:st={FfmpegProcess.Seconds(edits.ResultDurationMs - fadeMs)}:d={FfmpegProcess.Seconds(fadeMs)}");
            }

            var next = Next();
            graph.Append(';').Append(picture).AppendJoin(',', fades).Append(next);
            picture = next;
        }

        return picture;
    }

    /// <summary>
    /// The close-ups as one <c>perspective</c> on a steady <see cref="ZOOM_FPS"/>: its zoom and place are worked out for
    /// every frame from the frame count, each close-up easing in and out (<see cref="PictureLooks.Ease"/>) over its time
    /// in the result. Null when there are none in the result.
    /// </summary>
    private static string? ZoomFilter(EditDecisionList edits)
    {
        var looks = edits.Looks;
        List<(string Amount, string Side, string X, string Y)> zooms = [];
        foreach (var zoom in looks.Zooms.Select(looks.Framing))
        {
            if (PictureLooks.ZoomTiming(zoom, edits) is not { } timing)
            {
                continue;
            }

            var t = string.Create(CultureInfo.InvariantCulture, $"(on/{ZOOM_FPS})");
            var start = FfmpegProcess.Seconds(timing.StartMs);
            var end = FfmpegProcess.Seconds(timing.EndMs);
            var ramp = FfmpegProcess.Seconds(timing.RampMs);
            var u = string.Create(CultureInfo.InvariantCulture, $"clip(min({t}-{start},{end}-{t})/{ramp},0,1)");
            var from = PictureLooks.ZoomTarget(zoom.Area, looks.Crop);
            if (!zoom.Moves)
            {
                zooms.Add(($"({u}*{u}*(3-2*{u}))", Number(from.Width), Number(from.X), Number(from.Y)));
                continue;
            }

            // A moving close-up glides from its area to its end area, eased, between easing in and easing out.
            var to = PictureLooks.ZoomTarget(zoom.EndArea!.Value, looks.Crop);
            var glideStart = FfmpegProcess.Seconds(timing.StartMs + timing.RampMs);
            var glide = FfmpegProcess.Seconds(PictureLooks.GlideMs(timing));
            var p = string.Create(CultureInfo.InvariantCulture, $"clip(({t}-{glideStart})/{glide},0,1)");
            var g = $"({p}*{p}*(3-2*{p}))";
            string Between(double a, double b) => string.Create(CultureInfo.InvariantCulture, $"({a:0.######}+{b - a:0.######}*{g})");
            zooms.Add(($"({u}*{u}*(3-2*{u}))", Between(from.Width, to.Width), Between(from.X, to.X), Between(from.Y, to.Y)));
        }

        if (zooms.Count == 0)
        {
            return null;
        }

        // The window shown, as fractions of the frame: its left, top and side. perspective maps it onto the whole frame at
        // sub-pixel precision; zoompan rounds the window to whole pixels every frame, which shakes a slow glide.
        var side = $"(1-({string.Join('+', zooms.Select(zoom => $"{zoom.Amount}*(1-{zoom.Side})"))}))";
        var left = $"({string.Join('+', zooms.Select(zoom => $"{zoom.Amount}*{zoom.X}"))})*W";
        var top = $"({string.Join('+', zooms.Select(zoom => $"{zoom.Amount}*{zoom.Y}"))})*H";
        var right = $"{left}+{side}*W";
        var bottom = $"{top}+{side}*H";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"fps={ZOOM_FPS},perspective=x0='{left}':y0='{top}':x1='{right}':y1='{top}':x2='{left}':y2='{bottom}':x3='{right}':y3='{bottom}'")
            + ZOOM_SAMPLING;
    }

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>
    /// The picture made into <paramref name="canvas"/>'s shape: fitted inside it over a blurred copy of itself, or, with
    /// <paramref name="fill"/> and a narrower shape, filling it with a window that follows what matters
    /// (<see cref="Reframe"/>), moved to a fraction of a pixel each frame so a pan is smooth.
    /// </summary>
    private static string ShapeFilter(EditDecisionList edits, (int Width, int Height) canvas, (int Width, int Height)? frame, bool fill)
    {
        var size = string.Create(CultureInfo.InvariantCulture, $"{canvas.Width}:{canvas.Height}");
        if (!fill || frame is not { } picture || picture.Width * canvas.Height <= picture.Height * canvas.Width)
        {
            return ClipReel.FitOverBlur(canvas.Width, canvas.Height, "s") + "setsar=1";
        }

        // The window is the shape's width at the picture's full height; its middle follows the focus, kept inside the picture.
        var width = canvas.Width * picture.Height / (double)(canvas.Height * picture.Width);
        var share = Number(width);
        var focus = Reframe.Expression(Reframe.FocusTrack(edits, width), string.Create(CultureInfo.InvariantCulture, $"(on/{ZOOM_FPS})"));
        var left = $"clip(({focus})-{share}/2,0,1-{share})*W";
        var right = $"{left}+{share}*W";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"fps={ZOOM_FPS},perspective=x0='{left}':y0=0:x1='{right}':y1=0:x2='{left}':y2=H:x3='{right}':y3=H{ZOOM_SAMPLING},scale={size},setsar=1");
    }

    /// <summary>
    /// Lays the caption or mark picture of input <paramref name="input"/> over <paramref name="picture"/> while
    /// <paramref name="shown"/> (result time); animated, it fades, rises or grows about <paramref name="centre"/>
    /// (fractions of the frame) as <see cref="LookMotion.PoseAt"/> has the preview draw it. Returns the new label.
    /// </summary>
    private static string AppendOverlay(
        StringBuilder graph, string picture, int input, LookMotion motion, IReadOnlyList<TimeRange> shown, (double X, double Y) centre, Func<string> next)
    {
        if (motion.IsNone)
        {
            var still = next();
            graph.Append(';').Append(picture).Append(CultureInfo.InvariantCulture, $"[{input}:v]overlay=0:0:enable='{Enable(shown)}'{still}");
            return still;
        }

        var (start, end) = (shown[0].StartMs, shown[^1].EndMs);
        var length = (long)Math.Round(motion.EndLengthMs(end - start));
        var fadeLength = motion.Kind == LookAnimation.Pop ? Math.Max(1, length / 2) : length;
        var amount = motion.AmountExpression(start, end);
        var moving = next();
        graph.Append(CultureInfo.InvariantCulture, $";[{input}:v]format=rgba")
            .Append(CultureInfo.InvariantCulture, $",fade=t=in:st={FfmpegProcess.Seconds(start)}:d={FfmpegProcess.Seconds(fadeLength)}:alpha=1")
            .Append(CultureInfo.InvariantCulture, $",fade=t=out:st={FfmpegProcess.Seconds(end - fadeLength)}:d={FfmpegProcess.Seconds(fadeLength)}:alpha=1");
        var (x, y) = ("0", "0");
        if (motion.Kind == LookAnimation.Pop)
        {
            var scale = string.Create(CultureInfo.InvariantCulture, $"({LookMotion.POP_FROM}+{1 - LookMotion.POP_FROM}*{amount})");
            graph.Append(CultureInfo.InvariantCulture, $",scale=w='max(2,iw*{scale})':h='max(2,ih*{scale})':eval=frame");
            x = string.Create(CultureInfo.InvariantCulture, $"'{centre.X:0.####}*(main_w-overlay_w)'");
            y = string.Create(CultureInfo.InvariantCulture, $"'{centre.Y:0.####}*(main_h-overlay_h)'");
        }
        else if (motion.Kind == LookAnimation.SlideUp)
        {
            y = string.Create(CultureInfo.InvariantCulture, $"'main_h*{LookMotion.RISE}*(1-{amount})'");
        }

        var laid = next();
        graph.Append(moving).Append(';').Append(picture).Append(moving)
            .Append(CultureInfo.InvariantCulture, $"overlay=x={x}:y={y}:enable='{Enable(shown)}'{laid}");
        return laid;
    }

    /// <summary>
    /// A card's background laid over <paramref name="picture"/> while <paramref name="shown"/> (result time): a dark
    /// fill lighter in the middle, or the picture blurred and darkened; it comes and goes as
    /// <see cref="PictureLooks.CardLevelAt"/> says. Returns the new label.
    /// </summary>
    private static string AppendCardBackground(
        StringBuilder graph,
        string picture,
        CaptionCard card,
        IReadOnlyList<TimeRange> shown,
        long resultDurationMs,
        (int Width, int Height)? frame,
        int index,
        Func<string> next)
    {
        var range = new TimeRange(shown[0].StartMs, shown[^1].EndMs);
        string look;
        if (card == CaptionCard.Blurred)
        {
            var luma = frame is { } size ? Math.Max(1, Math.Min((Math.Min(size.Width, size.Height) / 2) - 1, size.Height / CARD_BLUR_HEIGHT_DIVISOR)) : CARD_BLUR_RADIUS;
            var chroma = Math.Max(1, frame is { } half ? Math.Min(luma / 2, (Math.Min(half.Width, half.Height) / 4) - 1) : luma / 2);
            look = string.Create(
                CultureInfo.InvariantCulture,
                $"boxblur=luma_radius={luma}:luma_power=2:chroma_radius={chroma}:chroma_power=2,drawbox=x=0:y=0:w=iw:h=ih:color=black@{CARD_SHADE}:t=fill");
        }
        else
        {
            look = $"drawbox=x=0:y=0:w=iw:h=ih:color={CARD_COLOR}:t=fill,vignette=angle={CARD_VIGNETTE}";
        }

        List<string> fades = [];
        var fadeMs = PictureLooks.CardFadeMs(range);
        if (range.StartMs > 0)
        {
            fades.Add($"fade=t=in:st={FfmpegProcess.Seconds(range.StartMs)}:d={FfmpegProcess.Seconds(fadeMs)}:alpha=1");
        }

        if (range.EndMs < resultDurationMs)
        {
            fades.Add($"fade=t=out:st={FfmpegProcess.Seconds(range.EndMs - fadeMs)}:d={FfmpegProcess.Seconds(fadeMs)}:alpha=1");
        }

        var laid = next();
        graph.Append(';').Append(picture).Append(CultureInfo.InvariantCulture, $"split=2[kb{index}][ks{index}];[ks{index}]{look},format=yuva420p");
        foreach (var fade in fades)
        {
            graph.Append(',').Append(fade);
        }

        graph.Append(CultureInfo.InvariantCulture, $"[kz{index}];[kb{index}][kz{index}]overlay=0:0:enable='{Enable(shown)}'{laid}");
        return laid;
    }

    /// <summary>An ffmpeg <c>enable</c> expression true over <paramref name="ranges"/> (result time): their <c>between</c>s added up.</summary>
    private static string Enable(IReadOnlyList<TimeRange> ranges)
    {
        StringBuilder enable = new();
        foreach (var range in ranges)
        {
            if (enable.Length > 0)
            {
                enable.Append('+');
            }

            enable.Append(CultureInfo.InvariantCulture, $"between(t,{FfmpegProcess.Seconds(range.StartMs)},{FfmpegProcess.Seconds(range.EndMs)})");
        }

        return enable.ToString();
    }

    /// <summary>True when the looks need the picture's size in pixels: anything but the fades.</summary>
    private static bool NeedsPictureSize(PictureLooks looks) =>
        looks.Hidden.Count > 0 || looks.Crop != null || looks.Captions.Count > 0 || looks.Marks.Count > 0 || looks.Zooms.Count > 0;

    /// <summary>
    /// Draws each caption, then each mark, to a picture the size of the cropped frame, in <paramref name="folder"/>, in
    /// order.
    /// </summary>
    private static async Task<(IReadOnlyList<string> Captions, IReadOnlyList<string> Marks)> WriteOverlaysAsync(
        EditDecisionList edits, Mp4StreamInfo info, VideoSaveOptions options, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var (width, height) = PictureLooksPainter.CroppedSize(info.Width!.Value, info.Height!.Value, edits.Looks, even: true);

        // Words are laid out on the shape saved to, when there is one; marks stay on the picture they point into.
        var (wordWidth, wordHeight) = options.Canvas ?? (width, height);
        List<string> captions = [];
        for (var index = 0; index < edits.Looks.Captions.Count; index++)
        {
            var caption = edits.Looks.Captions[index];
            var png = await Task.Run(() => PictureLooksPainter.RenderCaptionPng(caption, wordWidth, wordHeight), cancellationToken).ConfigureAwait(false);
            var path = Path.Combine(folder, string.Format(CultureInfo.InvariantCulture, CAPTION_FILE_FORMAT, index));
            await File.WriteAllBytesAsync(path, png, cancellationToken).ConfigureAwait(false);
            captions.Add(path);
        }

        List<string> marks = [];
        var region = edits.Looks.Crop ?? PictureRect.Whole;
        for (var index = 0; index < edits.Looks.Marks.Count; index++)
        {
            var mark = edits.Looks.Marks[index];
            var png = await Task.Run(() => PictureLooksPainter.RenderMarkPng(mark, width, height, region), cancellationToken).ConfigureAwait(false);
            var path = Path.Combine(folder, string.Format(CultureInfo.InvariantCulture, MARK_FILE_FORMAT, index));
            await File.WriteAllBytesAsync(path, png, cancellationToken).ConfigureAwait(false);
            marks.Add(path);
        }

        return (captions, marks);
    }

    private void DeleteCaptions(string? folder)
    {
        if (folder == null || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"Mp4Cutter - caption pictures left behind. Folder={folder} Reason={exception.Message}");
        }
    }
    /// <summary>The written picture size: the source's, grown to even by the pad filter.</summary>
    private static int EvenUp(int? pixels) => pixels is { } value ? (value + 1) / 2 * 2 : 0;

    /// <summary>True when <paramref name="arguments"/> would make a command line too long to start on Windows.</summary>
    internal static bool IsTooLongForCommandLine(string ffmpegPath, IReadOnlyList<string> arguments) =>
        ffmpegPath.Length + arguments.Sum(argument => argument.Length + 3) > MAX_COMMAND_CHARS;

    /// <summary>
    /// The same arguments with the filter graph read from <paramref name="graphPath"/> (which the caller writes the graph
    /// to) instead of given inline; <paramref name="oldSyntax"/> for an ffmpeg older than 7.
    /// </summary>
    internal static IReadOnlyList<string> WithGraphFromFile(IReadOnlyList<string> arguments, string graphPath, bool oldSyntax)
    {
        List<string> changed = [.. arguments];
        var at = changed.IndexOf(FILTER_GRAPH_OPTION);
        if (at < 0 || at + 1 >= changed.Count)
        {
            return arguments;
        }

        changed[at] = oldSyntax ? OLD_GRAPH_FILE_OPTION : GRAPH_FILE_OPTION;
        changed[at + 1] = graphPath;
        return changed;
    }

    private async Task<Mp4CutResult> RunAsync(CutJob cut, string encoder, CancellationToken cancellationToken)
    {
        var edits = cut.Edits;
        var arguments = BuildArguments(
            cut.SourcePath, edits, cut.Info.HasAudio, encoder, cut.DestinationPath, cut.Options, cut.Info.Height, cut.Info.Width, cut.Captions, cut.Marks);
        string? graphPath = null;
        FfmpegRunResult run;
        try
        {
            if (IsTooLongForCommandLine(cut.FfmpegPath, arguments))
            {
                var graph = arguments[arguments.ToList().IndexOf(FILTER_GRAPH_OPTION) + 1];
                var folder = Path.Combine(Path.GetTempPath(), CAPTION_FOLDER);
                Directory.CreateDirectory(folder);
                graphPath = Path.Combine(folder, string.Format(CultureInfo.InvariantCulture, GRAPH_FILE_FORMAT, Guid.NewGuid()));
                await File.WriteAllTextAsync(graphPath, graph, cancellationToken).ConfigureAwait(false);
                log.Info($"Mp4Cutter - filter graph passed in a file. GraphChars={graph.Length}");
                run = await RunFfmpegAsync(cut, WithGraphFromFile(arguments, graphPath, oldSyntax: false), cancellationToken);
                if (!run.Succeeded && !run.Cancelled && run.StderrTail.Contains(UNRECOGNIZED_OPTION, StringComparison.Ordinal))
                {
                    log.Info("Mp4Cutter - an ffmpeg older than 7: the filter graph file passed the old way.");
                    run = await RunFfmpegAsync(cut, WithGraphFromFile(arguments, graphPath, oldSyntax: true), cancellationToken);
                }
            }
            else
            {
                run = await RunFfmpegAsync(cut, arguments, cancellationToken);
            }
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            log.Warn($"Mp4Cutter - ffmpeg could not start. Reason={exception.Message}");
            return Mp4CutResult.Failed(Mp4CutFailure.NoFfmpeg, exception.Message);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"Mp4Cutter - the filter graph file could not be written. Reason={exception.Message}");
            return Mp4CutResult.Failed(Mp4CutFailure.FileError, exception.Message);
        }
        finally
        {
            DeleteGraph(graphPath);
        }

        if (run.Cancelled)
        {
            return Mp4CutResult.Failed(Mp4CutFailure.Cancelled, null);
        }

        if (run.TimedOut)
        {
            log.Warn($"Mp4Cutter - ffmpeg did not finish in time. TimeoutMinutes={TIMEOUT_MINUTES}");
            return Mp4CutResult.Failed(Mp4CutFailure.TimedOut, null);
        }

        if (!run.Succeeded)
        {
            log.Warn($"Mp4Cutter - ffmpeg failed. Encoder={encoder} ExitCode={run.ExitCode} Error={run.StderrTail.Trim()}");
            return Mp4CutResult.Failed(Mp4CutFailure.FfmpegFailed, run.StderrTail.Trim());
        }

        if (cut.Options.IsGif)
        {
            var written = new FileInfo(cut.DestinationPath);
            if (!written.Exists || written.Length == 0)
            {
                return Mp4CutResult.Failed(Mp4CutFailure.OutputInvalid, null);
            }

            cut.Progress?.Report(1);
            var (gifWidth, gifHeight) = WrittenSize(cut);
            return new Mp4CutResult(Mp4CutFailure.None, null, edits.ResultDurationMs, gifWidth, gifHeight);
        }

        try
        {
            var layout = Mp4BoxInspector.Inspect(cut.DestinationPath);
            var tolerance = Math.Max(MIN_DURATION_TOLERANCE_MS, (long)(edits.ResultDurationMs * DURATION_TOLERANCE_RATIO));
            if (!layout.HasMoov || Math.Abs(layout.DurationMs - edits.ResultDurationMs) > tolerance)
            {
                log.Warn($"Mp4Cutter - output does not match the edit. HasMoov={layout.HasMoov} DurationMs={layout.DurationMs} ExpectedMs={edits.ResultDurationMs}");
                return Mp4CutResult.Failed(Mp4CutFailure.OutputInvalid, null);
            }

            cut.Progress?.Report(1);
            var (width, height) = WrittenSize(cut);
            return new Mp4CutResult(Mp4CutFailure.None, null, layout.DurationMs, width, height);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"Mp4Cutter - output unreadable. Reason={exception.Message}");
            return Mp4CutResult.Failed(Mp4CutFailure.FileError, exception.Message);
        }
    }

    private Task<FfmpegRunResult> RunFfmpegAsync(CutJob cut, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        FfmpegProgressParser parser = new();
        return FfmpegProcess.RunAsync(
            cut.FfmpegPath,
            arguments,
            TimeSpan.FromMinutes(TIMEOUT_MINUTES),
            null,
            FfmpegProcess.DEFAULT_STDERR_TAIL_CHARS,
            cancellationToken,
            line => ReportProgress(parser.Accept(line), cut.Edits.ResultDurationMs, cut.Progress));
    }

    private void DeleteGraph(string? path)
    {
        if (path == null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"Mp4Cutter - filter graph file left behind. Path={path} Reason={exception.Message}");
        }
    }

    /// <summary>The written picture size: the source's, or scaled to the size chosen, grown to even either way.</summary>
    private static (int Width, int Height) WrittenSize(CutJob cut)
    {
        if (cut.Info is not { Width: { } sourceWidth, Height: { } sourceHeight })
        {
            return (EvenUp(cut.Info.Width), EvenUp(cut.Info.Height));
        }

        if (cut.Options.Canvas is { } canvas)
        {
            return canvas;
        }

        var (width, height) = PictureLooksPainter.CroppedSize(sourceWidth, sourceHeight, cut.Edits.Looks, even: true);
        if (cut.Options.IsGif)
        {
            var scale = Math.Min(1, (double)VideoSaveOptions.GIF_MAX_EDGE / Math.Max(width, height));
            return (EvenUp((int)Math.Round(width * scale)), EvenUp((int)Math.Round(height * scale)));
        }

        if (cut.Options.TargetHeight(height) is { } target)
        {
            return (VideoSaveOptions.ScaledWidth(width, height, target), EvenUp(target));
        }

        return (EvenUp(width), EvenUp(height));
    }

    /// <summary>A <c>-progress</c> snapshot as a fraction of the result's length.</summary>
    private static void ReportProgress(FfmpegProgress? snapshot, long resultDurationMs, IProgress<double>? progress)
    {
        if (snapshot is { } value && progress != null && resultDurationMs > 0)
        {
            progress.Report(Math.Clamp((double)value.OutTimeUs / MICROSECONDS_PER_MILLISECOND / resultDurationMs, 0, 1));
        }
    }

    /// <summary>What stays the same between the first attempt and the software retry.</summary>
    private sealed record CutJob(
        string FfmpegPath,
        string SourcePath,
        EditDecisionList Edits,
        VideoSaveOptions Options,
        Mp4StreamInfo Info,
        string DestinationPath,
        IProgress<double>? Progress,
        IReadOnlyList<string> Captions,
        IReadOnlyList<string> Marks);
}
