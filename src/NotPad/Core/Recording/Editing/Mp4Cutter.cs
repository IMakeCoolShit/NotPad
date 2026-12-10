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
/// whole edit is a single ffmpeg run with one progress stream. Each piece is cut to whole frames of one steady rate and
/// its sound to exactly as many samples (<see cref="SavedFrames"/>), so a save with hundreds of cuts is still the edit's
/// length to the frame, its sound in step at every join, and each frame the one the preview shows. The encoder is the one recording uses; a hardware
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
/// silent. Cleaning the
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

    private const long MICROSECONDS_PER_MILLISECOND = 1_000;

    /// <summary>A piece's times are counted in this many parts of a saved frame, fine enough that the frame grid is exact.</summary>
    private const int FRAME_UNITS = 1_000;

    /// <summary>How far past its end a piece's picture is read, so its last frame can be the source frame just after the end.</summary>
    private const long PIECE_REACH_MS = 1_000;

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

    /// <summary>The joined picture gone on black past the video's end, under a caption or effect there.</summary>
    private const string TAIL_LABEL = "[vt]";
    private const string CAPTION_FILE_FORMAT = "caption-{0}.png";
    private const string MARK_FILE_FORMAT = "mark-{0}.png";
    private const string CAPTION_PREFIX = "caption";
    private const string MARK_PREFIX = "mark";

    /// <summary>A track's list, a picture of the items showing together in one of its stretches, and the clear picture between them.</summary>
    private const string TRACK_LIST_FORMAT = "{0}-track-{1}.ffconcat";
    private const string TRACK_PICTURE_FORMAT = "{0}-track-{1}-{2}.png";
    private const string CLEAR_PICTURE_FORMAT = "{0}-clear.png";

    /// <summary>An animated track's commands, named so the mixer they go to can take the same name.</summary>
    private const string TRACK_COMMANDS_FORMAT = "{0}_track_{1}.cmd";

    /// <summary>The frame rate a close-up is worked out at: the recorder's own.</summary>
    internal const int ZOOM_FPS = 30;

    /// <summary>
    /// A frame's moment counts as at or after a cut this little before it (seconds), so a frame on the cut is the next
    /// shot's though the sum that makes its moment falls a hair short.
    /// </summary>
    private const string ON_CUT_SLACK = "0.0005";

    /// <summary>How a close-up is sampled: smoothly between pixels, worked out again for every frame.</summary>
    private const string ZOOM_SAMPLING = ":interpolation=cubic:sense=source:eval=frame";

    /// <summary>Takes steady background noise down by up to 12 dB, the noise floor guessed at -25 dB: hiss and fans, not speech.</summary>
    internal const string NOISE_FILTER = "afftdn=nr=12:nf=-25";

    /// <summary>Evens the loudness out over a few seconds at a time, so a quiet voice comes up and a loud one comes down.</summary>
    internal const string EVEN_VOLUME_FILTER = "dynaudnorm=f=150:g=9:m=20:p=0.9";

    /// <summary>Frames held past a retimed piece's end, so cutting it at its exact count never runs short.</summary>
    private const int HELD_FRAMES = 2;

    /// <summary>
    /// More hidden areas than this are laid over in groups (<see cref="PlanHidden"/>): a filter or two each would make the
    /// chain hundreds long, which ffmpeg runs many times slower than the picture plays.
    /// </summary>
    internal const int MAX_SEPARATE_HIDDEN = 8;
    private const string HIDDEN_LIST_FORMAT = "hidden-track-{0}.ffconcat";
    private const string HIDDEN_PICTURE_FORMAT = "hidden-track-{0}-{1}.png";
    private const string HIDDEN_CLEAR_FORMAT = "hidden-track-{0}-clear.png";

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

            var hiddenGroups = info is { Width: > 0, Height: > 0 } ? PlanHidden(edits, info.Width.Value, info.Height.Value) : null;
            var captionFolder = edits.Looks.Captions.Count > 0 || edits.Looks.Marks.Count > 0 || hiddenGroups != null
                ? Path.Combine(Path.GetTempPath(), CAPTION_FOLDER, Guid.NewGuid().ToString("N"))
                : null;
            Mp4CutResult result;
            try
            {
                var (captions, marks) = captionFolder == null ? ([], []) : await WriteOverlaysAsync(edits, info, options, captionFolder, cancellationToken);
                if (hiddenGroups != null)
                {
                    await WriteHiddenAsync(captionFolder!, edits, hiddenGroups, info.Width!.Value, info.Height!.Value, cancellationToken);
                }

                var cut = new CutJob(
                    ffmpegPath, Path.GetFullPath(sourcePath), edits, options, info, Path.GetFullPath(destinationPath), progress, captions, marks, captionFolder);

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
        IReadOnlyList<string>? markImages = null,
        int fps = ZOOM_FPS)
    {
        var choices = options ?? VideoSaveOptions.Default;
        var withAudio = hasAudio && !choices.WithoutSound && !choices.IsGif;

        // With music the recording's own sound is mixed under it, so its chain ends one step short of the output.
        var music = choices.WithoutSound || choices.IsGif ? null : edits.Music;
        IReadOnlyList<VoiceOver> voices = choices.WithoutSound || choices.IsGif ? [] : [.. edits.Voices.Where(voice => voice.AtResultMs < edits.ResultDurationMs)];
        var soundLabel = music != null || voices.Count > 0 ? "[as]" : "[a]";
        StringBuilder graph = new();

        // Every piece is cut to its exact frames on the saved frame rate, and its sound to exactly as many samples, so
        // picture and sound are joined apart and stay in step at every join (SavedFrames). A piece shorter than half a
        // frame has no frames and is left out.
        List<int> played = [];
        for (var index = 0; index < edits.Pieces.Count; index++)
        {
            var piece = edits.Pieces[index];
            if (SavedFrames.Frames(piece, fps).Count == 0)
            {
                continue;
            }

            played.Add(index);
            graph.Append(CultureInfo.InvariantCulture, $"[0:v]{PieceFrames(piece, fps)}[v{index}];");
            if (withAudio)
            {
                graph.Append(CultureInfo.InvariantCulture, $"[0:a]{PieceSound(piece, edits, fps)}[a{index}];");
            }
        }

        var audioAfter = withAudio ? AudioAfterJoin(edits) : [];
        var joinedSound = audioAfter.Count > 0 ? "[ac]" : soundLabel;
        if (edits.Transitions.Count > 0)
        {
            AppendTransitions(graph, edits, played, withAudio, joinedSound, fps);
        }
        else
        {
            // One concat even for one piece keeps a single code path.
            graph.AppendJoin(string.Empty, played.Select(index => string.Create(CultureInfo.InvariantCulture, $"[v{index}]")))
                .Append(CultureInfo.InvariantCulture, $"concat=n={played.Count}:v=1:a=0,{Renumbered(fps)}[vc]");
            if (withAudio)
            {
                graph.Append(';')
                    .AppendJoin(string.Empty, played.Select(index => string.Create(CultureInfo.InvariantCulture, $"[a{index}]")))
                    .Append(CultureInfo.InvariantCulture, $"concat=n={played.Count}:v=0:a=1").Append(joinedSound);
            }
        }

        if (audioAfter.Count > 0)
        {
            graph.Append(";[ac]").AppendJoin(',', audioAfter).Append(soundLabel);
        }

        // A caption or effect past the video's end: the picture goes on black under it, as CapCut lengthens a project
        // (the sound goes on silent, in AudioAfterJoin).
        if (edits.TailMs > 0)
        {
            graph.Append(CultureInfo.InvariantCulture, $";[vc]tpad=stop_mode=add:stop_duration={FfmpegProcess.Seconds(edits.TailMs)}:color=black{TAIL_LABEL}");
        }

        var captions = captionImages ?? [];
        var marks = markImages ?? [];
        var (captionLayers, markLayers) = PlanOverlays(edits, captions.Count, marks.Count);
        var hiddenGroups = sourceWidth is > 0 && sourceHeight is > 0 ? PlanHidden(edits, sourceWidth.Value, sourceHeight.Value) : null;
        var overlayInputs = captionLayers.Count + markLayers.Count + (hiddenGroups?.Count ?? 0);
        // What is said: the recording's own sound and the voice-overs over it, which the music is lowered under.
        var speech = withAudio ? soundLabel : null;
        if (voices.Count > 0)
        {
            var firstVoice = 1 + overlayInputs + (music != null ? 1 : 0);
            speech = AppendVoices(graph, voices, firstVoice, edits.ResultDurationMs, speech);
        }

        if (music != null)
        {
            // The music is the input after every picture; looped by -stream_loop, then cut to the result's length.
            var input = 1 + overlayInputs;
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

        var picture = AppendLooks(graph, edits, sourceWidth, sourceHeight, captions.Count, new OverlayPlan(captionLayers, markLayers, hiddenGroups), choices);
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
        AddOverlayInputs(inputs, captionLayers, captions, CAPTION_PREFIX, [.. edits.Looks.Captions.Select(caption => caption.Motion)], edits.ResultDurationMs);
        AddOverlayInputs(inputs, markLayers, marks, MARK_PREFIX, [.. edits.Looks.Marks.Select(mark => mark.Motion)], edits.ResultDurationMs);
        for (var group = 0; group < (hiddenGroups?.Count ?? 0); group++)
        {
            inputs.AddRange(["-f", "concat", "-safe", "0", "-i", string.Format(CultureInfo.InvariantCulture, HIDDEN_LIST_FORMAT, group)]);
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
    /// Joins the <paramref name="played"/> pieces with the edit's transitions: the pieces between two transitions are
    /// concatenated (picture and sound apart), each such group given one time base, then every group is blended into the
    /// result so far with <c>xfade</c> from its first frame, over exactly the frames the two overlap (and the sound with
    /// <c>acrossfade</c> over exactly as many samples), ending in <c>[vc]</c> and <paramref name="audioLabel"/>.
    /// </summary>
    private static void AppendTransitions(StringBuilder graph, EditDecisionList edits, IReadOnlyList<int> played, bool withAudio, string audioLabel, int fps)
    {
        List<(List<int> Pieces, JoinTransition? Into)> groups = [];
        foreach (var index in played)
        {
            var transition = edits.TransitionAt(edits.Pieces[index].Source.StartMs);
            if (groups.Count == 0 || transition != null)
            {
                groups.Add(([index], transition));
            }
            else
            {
                groups[^1].Pieces.Add(index);
            }
        }

        string Labels(IEnumerable<int> pieces, char kind) =>
            string.Concat(pieces.Select(index => string.Create(CultureInfo.InvariantCulture, $"[{kind}{index}]")));

        for (var group = 0; group < groups.Count; group++)
        {
            var pieces = groups[group].Pieces;
            graph.Append(Labels(pieces, 'v'))
                .Append(CultureInfo.InvariantCulture, $"concat=n={pieces.Count}:v=1:a=0,{Renumbered(fps)},format=yuv420p[gv{group}];");
            if (withAudio)
            {
                graph.Append(Labels(pieces, 'a')).Append(CultureInfo.InvariantCulture, $"concat=n={pieces.Count}:v=0:a=1[ga{group}];");
            }
        }

        var video = "[gv0]";
        var sound = "[ga0]";
        for (var group = 1; group < groups.Count; group++)
        {
            var transition = groups[group].Into!.Value;
            var start = SavedFrames.Frames(edits.Pieces[groups[group].Pieces[0]], fps).First;
            var (lastFirst, lastCount) = SavedFrames.Frames(edits.Pieces[groups[group - 1].Pieces[^1]], fps);
            var overlap = Math.Max(1, lastFirst + lastCount - start);
            var length = Number((double)overlap / fps);
            var offset = Number((double)start / fps);
            var last = group == groups.Count - 1;
            var videoOut = last ? "[vc]" : string.Create(CultureInfo.InvariantCulture, $"[xv{group}]");
            graph.Append(CultureInfo.InvariantCulture, $"{video}[gv{group}]xfade=transition={JoinTransition.FfmpegName(transition.Kind)}:duration={length}:offset={offset}{videoOut};");
            video = videoOut;
            if (withAudio)
            {
                var samples = SavedFrames.SampleAt(start + overlap, fps) - SavedFrames.SampleAt(start, fps);
                var soundOut = last ? audioLabel : string.Create(CultureInfo.InvariantCulture, $"[xa{group}]");
                graph.Append(CultureInfo.InvariantCulture, $"{sound}[ga{group}]acrossfade=ns={samples}{soundOut};");
                sound = soundOut;
            }
        }

        if (groups.Count == 1)
        {
            // Every transition fell on a piece too short to save: the one group is the whole result.
            graph.Append("[gv0]null[vc];");
            if (withAudio)
            {
                graph.Append("[ga0]anull").Append(audioLabel).Append(';');
            }
        }

        // The caller goes on from here as after a concat, which ends without a separator.
        graph.Length--;
    }

    /// <summary>
    /// A piece's picture, made exactly its frames on the saved <paramref name="fps"/>: each frame the first source frame
    /// at or after its moment (<see cref="SavedFrames"/>), the frames between dropped or repeated as the piece's speed
    /// asks, the last one held if the source runs out.
    /// </summary>
    /// <remarks>
    /// Times are counted in thousandths of a frame, where a source frame on the frame grid lands exactly. Each source
    /// frame is stamped just after the frame before it, and <c>fps</c> (rounding up) then shows, at every saved frame, the
    /// last one stamped at or before it: the first source frame at or after that moment. The cut reaches a little past
    /// the piece's end, so its last frame can be the one just after the end, as a grab there would show.
    /// </remarks>
    internal static string PieceFrames(KeptPiece piece, int fps)
    {
        var count = SavedFrames.Frames(piece, fps).Count;
        var startUnits = piece.Source.StartMs * fps;
        var sinceStart = piece.Factor == 1
            ? string.Create(CultureInfo.InvariantCulture, $"PREV_INPTS-{startUnits}")
            : string.Create(CultureInfo.InvariantCulture, $"(PREV_INPTS-{startUnits})/{Number(piece.Factor)}");
        var held = HELD_FRAMES + (int)Math.Ceiling(1 / piece.Factor);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"trim=start={FfmpegProcess.Seconds(piece.Source.StartMs)}:end={FfmpegProcess.Seconds(piece.Source.EndMs + PIECE_REACH_MS)},settb=1/{fps * FRAME_UNITS},"
            + $"setpts='if(isnan(PREV_INPTS),0,round({sinceStart})+1)',fps={fps}:round=up:start_time=0,"
            + $"tpad=stop_mode=clone:stop={held},trim=end_frame={count}");
    }

    /// <summary>
    /// After joining pieces' pictures: each frame stamped one saved frame after the one before. Every piece is exactly its
    /// frames, but a piece of one frame has no length to <c>concat</c>, so the next piece starts on the same moment and a
    /// frame-rate filter after it would drop one of the two; counting the frames instead keeps every one in its place.
    /// </summary>
    internal static string Renumbered(int fps) => string.Create(CultureInfo.InvariantCulture, $"settb=1/{fps},setpts=N,settb=AVTB");

    /// <summary>
    /// A piece's sound: cut from the source, retimed as its speed asks, faded where it meets a cut, then padded or cut to
    /// exactly as many samples as its frames last.
    /// </summary>
    internal static string PieceSound(KeptPiece piece, EditDecisionList edits, int fps)
    {
        var samples = SavedFrames.Samples(piece, fps);
        return string.Create(
                CultureInfo.InvariantCulture,
                $"atrim=start={FfmpegProcess.Seconds(piece.Source.StartMs)}:end={FfmpegProcess.Seconds(piece.Source.EndMs)},asetpts=PTS-STARTPTS,aresample={SavedFrames.SAMPLE_RATE}")
            + Retime(piece)
            + Fades(piece, edits, samples * 1_000 / SavedFrames.SAMPLE_RATE)
            + string.Create(CultureInfo.InvariantCulture, $",apad=whole_len={samples},atrim=end_sample={samples}");
    }

    /// <summary>
    /// The fades on one piece's sound where it meets a cut: in at the start of a run unless the result opens on the
    /// recording's start, out at the end of one unless the result closes on the recording's end; a change of speed
    /// inside a run is not a join. Each is at
    /// most half the piece, so a very short piece still fades both ways.
    /// </summary>
    private static string Fades(KeptPiece piece, EditDecisionList edits, long lengthMs)
    {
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
    /// A sped-up piece's sound: faster with its pitch kept, and silent past <see cref="SpeedRange.MAX_SOUND_FACTOR"/>.
    /// Nothing for a piece at normal speed.
    /// </summary>
    private static string Retime(KeptPiece piece)
    {
        if (piece.Factor == 1)
        {
            return string.Empty;
        }

        StringBuilder filters = new(",");
        filters.Append(AtempoChain(piece.Factor));
        if (!SpeedRange.KeepsSound(piece.Factor))
        {
            filters.Append(",volume=volume=0");
        }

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

        // Silence on past the video's end, to the result's end, under a caption or effect there.
        if (edits.TailMs > 0)
        {
            filters.Add($"apad=whole_dur={FfmpegProcess.Seconds(edits.ResultDurationMs)}");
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
        StringBuilder graph,
        EditDecisionList edits,
        int? sourceWidth,
        int? sourceHeight,
        int captionImages,
        OverlayPlan overlays,
        VideoSaveOptions choices)
    {
        var (captionLayers, markLayers, hiddenGroups) = overlays;
        var looks = edits.Looks;
        var picture = edits.TailMs > 0 ? TAIL_LABEL : "[vc]";
        var step = 0;
        string Next() => string.Create(CultureInfo.InvariantCulture, $"[p{step++}]");

        // Every piece, sped up or not, is already on the saved frame rate (PieceFrames), so the picture is steady here.
        if (sourceWidth is > 0 && sourceHeight is > 0)
        {
            var (width, height) = (sourceWidth.Value, sourceHeight.Value);
            if (hiddenGroups != null)
            {
                picture = AppendHiddenGroups(graph, picture, hiddenGroups, 1 + captionLayers.Count + markLayers.Count, Next);
            }

            for (var index = 0; index < (hiddenGroups == null ? looks.Hidden.Count : 0); index++)
            {
                var area = looks.Hidden[index];
                var shown = edits.EffectStretches(area.Shown);
                if (shown.Count == 0)
                {
                    continue;
                }

                var (x, y, w, h) = area.Area.ToPixels(width, height, even: true);
                var enable = Enable(shown);
                var next = Next();
                graph.Append(';').Append(picture);
                if (BlurOf(area, width, height) is not { } blur)
                {
                    graph.Append(CultureInfo.InvariantCulture, $"drawbox=x={x}:y={y}:w={w}:h={h}:color=black:t=fill:enable='{enable}'{next}");
                }
                else
                {
                    graph.Append(CultureInfo.InvariantCulture, $"split=2[hb{index}][hs{index}];[hs{index}]crop={w}:{h}:{x}:{y},")
                        .Append(CultureInfo.InvariantCulture, $"boxblur=luma_radius={blur.Luma}:luma_power=3:chroma_radius={blur.Chroma}:chroma_power=3[hz{index}];")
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

            var region = looks.Crop ?? PictureRect.Whole;
            (double X, double Y) MarkCentre(PictureMark mark) =>
                (((mark.Area.X + (mark.Area.Width / 2)) - region.X) / region.Width, ((mark.Area.Y + (mark.Area.Height / 2)) - region.Y) / region.Height);
            for (var layer = 0; layer < markLayers.Count; layer++)
            {
                // A track of still marks is laid over as one picture that changes; an animated mark moves about its middle.
                var input = 1 + captionLayers.Count + layer;
                if (markLayers[layer].IsAnimatedTrack)
                {
                    picture = AppendAnimatedTrack(
                        graph, picture, input, markLayers[layer], [.. markLayers[layer].Items.Select(item => Animated(edits, isText: false, looks.Marks[item].Shown, looks.Marks[item].Motion, MarkCentre(looks.Marks[item])))],
                        CommandsFile(MARK_PREFIX, layer), Next);
                    continue;
                }

                var mark = looks.Marks[markLayers[layer].Items[0]];
                var motion = markLayers[layer].IsTrack ? LookMotion.None : mark.Motion;
                picture = AppendOverlay(graph, picture, input, motion, markLayers[layer].Shown, MarkCentre(mark), Next);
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
            if (looks.Captions[index] is { IsCard: true } card && edits.TextStretches(card.Shown) is { Count: > 0 } shown)
            {
                picture = AppendCardBackground(graph, picture, card.Card, shown, edits.ResultDurationMs, wordFrame, index, Next);
            }
        }

        var frame = wordFrame ?? (Width: 0, Height: 0);
        (double X, double Y) CaptionCentre(Caption caption) => frame.Width > 0
            ? PictureLooksPainter.MotionCentre(caption, frame.Width, frame.Height)
            : LookMotion.CentreOf(caption.IsCard ? CaptionPlacement.Middle : caption.Placement);
        for (var layer = 0; layer < captionLayers.Count; layer++)
        {
            if (captionLayers[layer].IsAnimatedTrack)
            {
                picture = AppendAnimatedTrack(
                    graph, picture, 1 + layer, captionLayers[layer],
                    [.. captionLayers[layer].Items.Select(item => Animated(edits, isText: true, looks.Captions[item].Shown, looks.Captions[item].Motion, CaptionCentre(looks.Captions[item])))],
                    CommandsFile(CAPTION_PREFIX, layer), Next);
                continue;
            }

            var caption = looks.Captions[captionLayers[layer].Items[0]];
            var motion = captionLayers[layer].IsTrack ? LookMotion.None : caption.Motion;
            picture = AppendOverlay(graph, picture, 1 + layer, motion, captionLayers[layer].Shown, CaptionCentre(caption), Next);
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

            var t = FrameSeconds();
            var start = FfmpegProcess.Seconds(timing.StartMs);
            var end = FfmpegProcess.Seconds(timing.EndMs);
            // Eased in from the whole picture and out to it, or held from (and to) a cut: on from its frame, off at the next.
            var easeIn = timing.EaseInMs == 0 ? $"gte({t}+{ON_CUT_SLACK},{start})" : $"({t}-{start})/{FfmpegProcess.Seconds(timing.EaseInMs)}";
            var easeOut = timing.EaseOutMs == 0 ? $"lt({t}+{ON_CUT_SLACK},{end})" : $"({end}-{t})/{FfmpegProcess.Seconds(timing.EaseOutMs)}";
            var u = $"clip(min({easeIn},{easeOut}),0,1)";
            var from = PictureLooks.ZoomTarget(zoom.Area, looks.Crop);
            if (!zoom.Moves)
            {
                zooms.Add(($"({u}*{u}*(3-2*{u}))", Number(from.Width), Number(from.X), Number(from.Y)));
                continue;
            }

            // A moving close-up glides from its area to its end area, eased, between easing in and easing out.
            var to = PictureLooks.ZoomTarget(zoom.EndArea!.Value, looks.Crop);
            var glideStart = FfmpegProcess.Seconds(timing.StartMs + timing.EaseInMs);
            var glide = FfmpegProcess.Seconds(timing.GlideMs);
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
        // Each a sum over the close-ups, in halves (FfmpegExpression), so hundreds of them stay within ffmpeg's nesting limit.
        var side = $"(1-({FfmpegExpression.Sum([.. zooms.Select(zoom => $"{zoom.Amount}*(1-{zoom.Side})")])}))";
        var left = $"({FfmpegExpression.Sum([.. zooms.Select(zoom => $"{zoom.Amount}*{zoom.X}")])})*W";
        var top = $"({FfmpegExpression.Sum([.. zooms.Select(zoom => $"{zoom.Amount}*{zoom.Y}")])})*H";
        var right = $"{left}+{side}*W";
        var bottom = $"{top}+{side}*H";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"fps={ZOOM_FPS},perspective=x0='{left}':y0='{top}':x1='{right}':y1='{top}':x2='{left}':y2='{bottom}':x3='{right}':y3='{bottom}'")
            + ZOOM_SAMPLING;
    }

    /// <summary>
    /// The moment of the frame <c>perspective</c> is working on, in seconds, on the steady <see cref="ZOOM_FPS"/>: its
    /// frame count starts at 1, so the count itself put the camera a frame ahead of the preview.
    /// </summary>
    private static string FrameSeconds() => string.Create(CultureInfo.InvariantCulture, $"((on-1)/{ZOOM_FPS})");

    private static string Number(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>
    /// The picture made into <paramref name="canvas"/>'s shape: fitted inside it over a blurred copy of itself, or, with
    /// <paramref name="fill"/> and a narrower shape, filling it with a window that follows what matters
    /// (<see cref="Reframe"/>), moved to a fraction of a pixel each frame so a pan is smooth.
    /// </summary>
    private static string ShapeFilter(EditDecisionList edits, (int Width, int Height) canvas, (int Width, int Height)? frame, bool fill)
    {
        var size = string.Create(CultureInfo.InvariantCulture, $"{canvas.Width}:{canvas.Height}");
        if (!fill || frame is not { } picture || Reframe.WindowShare(canvas, picture) is not { } width)
        {
            return ClipReel.FitOverBlur(canvas.Width, canvas.Height, "s") + "setsar=1";
        }

        // The window is the shape's width at the picture's full height; its middle follows the focus, kept inside the picture.
        var share = Number(width);
        var focus = Reframe.Expression(Reframe.FocusTrack(edits, width), FrameSeconds());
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

    /// <summary>The name of the commands file of animated track <paramref name="layer"/> of captions or marks.</summary>
    private static string CommandsFile(string prefix, int layer) => string.Format(CultureInfo.InvariantCulture, TRACK_COMMANDS_FORMAT, prefix, layer);

    /// <summary>
    /// One item of an animated track: when it shows in the result (a caption, <paramref name="isText"/>, on past the
    /// video's end; a mark within it), first moment to last, how, and about where.
    /// </summary>
    private static (TimeRange Span, LookMotion Motion, (double X, double Y) Centre) Animated(
        EditDecisionList edits, bool isText, TimeRange shown, LookMotion motion, (double X, double Y) centre)
    {
        var inResult = isText ? edits.TextStretches(shown) : edits.EffectStretches(shown);
        return (new TimeRange(inResult[0].StartMs, inResult[^1].EndMs), motion, centre);
    }

    /// <summary>
    /// Lays an animated track (input <paramref name="input"/>) over <paramref name="picture"/>: its pictures made a steady
    /// stream, each item's see-through set frame by frame as it comes on and goes off (<see cref="AlphaCommands"/>, read
    /// from <paramref name="commandsFile"/>), and grown about its own middle or risen as the track's kind asks, as
    /// <see cref="LookMotion.PoseAt"/> has the preview draw it. Each item's amount is nought outside its own time, so the
    /// track's is their sum. Returns the new label.
    /// </summary>
    private static string AppendAnimatedTrack(
        StringBuilder graph,
        string picture,
        int input,
        OverlayLayer layer,
        IReadOnlyList<(TimeRange Span, LookMotion Motion, (double X, double Y) Centre)> items,
        string commandsFile,
        Func<string> next)
    {
        var pop = layer.Animation == LookAnimation.Pop;
        List<string> amounts = [];
        List<string> ends = [];
        List<string> xs = [];
        List<string> ys = [];
        foreach (var ((start, end), motion, centre) in items)
        {
            var length = (long)Math.Ceiling(motion.EndLengthMs(end - start));
            ends.Add(During(start, start + length));
            ends.Add(During(end - length, end));
            amounts.Add(motion.AmountExpression(start, end));
            xs.Add(string.Create(CultureInfo.InvariantCulture, $"{During(start, end)}*{centre.X:0.####}"));
            ys.Add(string.Create(CultureInfo.InvariantCulture, $"{During(start, end)}*{centre.Y:0.####}"));
        }

        // The mixer setting each frame's see-through runs only while an item comes on or goes off; the rest is solid.
        var mixer = Path.GetFileNameWithoutExtension(commandsFile);
        graph.Append(CultureInfo.InvariantCulture, $";[{input}:v]fps={ZOOM_FPS}:round=up,format=rgba,sendcmd=f={commandsFile},")
            .Append(CultureInfo.InvariantCulture, $"colorchannelmixer@{mixer}=aa=1:enable='{FfmpegExpression.Sum(ends)}'");
        var amount = $"({FfmpegExpression.Sum(amounts)})";
        var (x, y) = ("0", "0");
        if (pop)
        {
            var scale = string.Create(CultureInfo.InvariantCulture, $"({LookMotion.POP_FROM}+{1 - LookMotion.POP_FROM}*{amount})");
            graph.Append(CultureInfo.InvariantCulture, $",scale=w='max(2,iw*{scale})':h='max(2,ih*{scale})':eval=frame");
            x = $"'({FfmpegExpression.Sum(xs)})*(main_w-overlay_w)'";
            y = $"'({FfmpegExpression.Sum(ys)})*(main_h-overlay_h)'";
        }
        else if (layer.Animation == LookAnimation.SlideUp)
        {
            y = string.Create(CultureInfo.InvariantCulture, $"'main_h*{LookMotion.RISE}*(1-{amount})'");
        }

        var moving = next();
        var laid = next();
        graph.Append(moving).Append(';').Append(picture).Append(moving)
            .Append(CultureInfo.InvariantCulture, $"overlay=x={x}:y={y}:enable='{Enable(layer.Shown)}'{laid}");
        return laid;
    }

    /// <summary>
    /// The commands that set an animated track's see-through for every frame of its items coming on and going off, on
    /// the steady <see cref="ZOOM_FPS"/>, each as <see cref="LookMotion.PoseAt"/> works it out for the preview, sent to
    /// the mixer named <paramref name="mixer"/>.
    /// </summary>
    internal static string AlphaCommands(IReadOnlyList<(TimeRange Span, LookMotion Motion)> items, string mixer)
    {
        StringBuilder commands = new();
        foreach (var ((start, end), motion) in items)
        {
            var length = (long)Math.Ceiling(motion.EndLengthMs(end - start));
            foreach (var (from, to) in new[] { (start, start + length), (end - length, end) })
            {
                for (var frame = (long)Math.Ceiling(from * ZOOM_FPS / 1_000d); frame * 1_000d / ZOOM_FPS < to; frame++)
                {
                    // The frame's moment rounded down to the microsecond, so the command is in force as the frame comes.
                    var seconds = Math.Floor(frame * 1_000_000d / ZOOM_FPS) / 1_000_000;
                    var alpha = motion.PoseAt(frame * 1_000d / ZOOM_FPS, start, end).Alpha;
                    commands.Append(CultureInfo.InvariantCulture, $"{seconds:0.######} colorchannelmixer@{mixer} aa {alpha:0.####};").Append('\n');
                }
            }
        }

        return commands.ToString();
    }

    /// <summary>1 from <paramref name="startMs"/> up to (not at) <paramref name="endMs"/> of the result, else 0.</summary>
    private static string During(long startMs, long endMs) =>
        string.Create(CultureInfo.InvariantCulture, $"gte(t,{FfmpegProcess.Seconds(startMs)})*lt(t,{FfmpegProcess.Seconds(endMs)})");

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

    /// <summary>
    /// An ffmpeg <c>enable</c> expression true over <paramref name="ranges"/> (result time): their <c>between</c>s added
    /// up, in halves when there are many (<see cref="FfmpegExpression"/>), so any number of them saves.
    /// </summary>
    internal static string Enable(IReadOnlyList<TimeRange> ranges) => FfmpegExpression.Sum(
        [.. ranges.Select(range => string.Create(
            CultureInfo.InvariantCulture, $"between(t,{FfmpegProcess.Seconds(range.StartMs)},{FfmpegProcess.Seconds(range.EndMs)})"))]);

    /// <summary>
    /// The captions and the marks that have pictures, each made into as few inputs as their drawing order allows
    /// (<see cref="OverlayTrack"/>): captions are inputs 1, 2... in this order, the marks after them.
    /// </summary>
    internal static (IReadOnlyList<OverlayLayer> Captions, IReadOnlyList<OverlayLayer> Marks) PlanOverlays(
        EditDecisionList edits, int captionImages, int markImages)
    {
        var looks = edits.Looks;
        var captions = OverlayTrack.Plan(
            [.. looks.Captions.Take(captionImages).Select((caption, index) => new OverlayItem(index, edits.TextStretches(caption.Shown), caption.Motion.IsNone, caption.Motion.Kind))]);
        var marks = OverlayTrack.Plan(
            [.. looks.Marks.Take(markImages).Select((mark, index) => new OverlayItem(index, edits.EffectStretches(mark.Shown), mark.Motion.IsNone, mark.Motion.Kind))]);
        return (captions, marks);
    }

    /// <summary>
    /// The inputs for <paramref name="layers"/>: a track's list read as one stream of timed pictures, a single still
    /// picture as it is, and an animated one as a stream of its picture, so each frame can be faded, moved or scaled.
    /// </summary>
    private static void AddOverlayInputs(
        List<string> inputs, IReadOnlyList<OverlayLayer> layers, IReadOnlyList<string> images, string prefix, IReadOnlyList<LookMotion> motions, long resultDurationMs)
    {
        for (var layer = 0; layer < layers.Count; layer++)
        {
            if (layers[layer].IsTrack)
            {
                // A list's pictures are named relative to it, and its rate option needs the list trusted: it is ours.
                inputs.AddRange(["-f", "concat", "-safe", "0", "-i", TrackFile(images, string.Format(CultureInfo.InvariantCulture, TRACK_LIST_FORMAT, prefix, layer))]);
                continue;
            }

            var item = layers[layer].Items[0];
            if (item < motions.Count && !motions[item].IsNone)
            {
                inputs.AddRange(["-loop", "1", "-framerate", ZOOM_FPS.ToString(CultureInfo.InvariantCulture), "-t", FfmpegProcess.Seconds(resultDurationMs)]);
            }

            inputs.AddRange(["-i", images[item]]);
        }
    }

    /// <summary>
    /// How hard a hidden area is blurred, in pixels on a <paramref name="width"/> by <paramref name="height"/> picture:
    /// null when it is covered instead, by choice or because it is too small to blur.
    /// </summary>
    internal static (int Luma, int Chroma)? BlurOf(HiddenArea area, int width, int height)
    {
        var (_, _, w, h) = area.Area.ToPixels(width, height, even: true);
        if (area.Style == HideStyle.Solid || Math.Min(w, h) < MIN_BLUR_PIXELS)
        {
            return null;
        }

        var luma = Math.Max(1, Math.Min((Math.Min(w, h) / 2) - 1, Math.Max(MIN_BLUR_RADIUS, height / BLUR_HEIGHT_DIVISOR)));
        return (luma, Math.Max(1, Math.Min(luma, (Math.Min(w, h) / 4) - 1)));
    }

    /// <summary>
    /// Many hidden areas as a few groups: those blurred alike share one blur of the whole picture, shown through a
    /// track of masks that are white where they show; the covered ones are one track of black boxes laid over last.
    /// Null for a few, which are laid over one by one, each blurring only its own box.
    /// </summary>
    internal static IReadOnlyList<HiddenGroup>? PlanHidden(EditDecisionList edits, int width, int height)
    {
        var areas = edits.Looks.Hidden.Select((area, index) => (Area: area, Item: new OverlayItem(index, edits.EffectStretches(area.Shown), Still: true)))
            .Where(pair => pair.Item.Shown.Count > 0)
            .ToList();
        if (areas.Count <= MAX_SEPARATE_HIDDEN)
        {
            return null;
        }

        return [.. areas.GroupBy(pair => BlurOf(pair.Area, width, height))
            .OrderBy(group => group.Key == null)
            .ThenBy(group => group.Key?.Luma)
            .ThenBy(group => group.Key?.Chroma)
            .Select(group => new HiddenGroup(group.Key, [.. group.Select(pair => pair.Item)]))];
    }

    /// <summary>The hidden areas' groups laid over <paramref name="picture"/>, their tracks inputs <paramref name="firstInput"/> on.</summary>
    private static string AppendHiddenGroups(StringBuilder graph, string picture, IReadOnlyList<HiddenGroup> groups, int firstInput, Func<string> next)
    {
        for (var group = 0; group < groups.Count; group++)
        {
            var input = firstInput + group;
            var enable = Enable(groups[group].Shown);
            var laid = next();
            if (groups[group].Blur is { } blur)
            {
                graph.Append(';').Append(picture)
                    .Append(CultureInfo.InvariantCulture, $"split=2[gb{group}][gs{group}];[gs{group}]")
                    .Append(CultureInfo.InvariantCulture, $"boxblur=luma_radius={blur.Luma}:luma_power=3:chroma_radius={blur.Chroma}:chroma_power=3:enable='{enable}'[gl{group}];")
                    .Append(CultureInfo.InvariantCulture, $"[{input}:v]format=gray[gm{group}];[gl{group}][gm{group}]alphamerge[gz{group}];")
                    .Append(CultureInfo.InvariantCulture, $"[gb{group}][gz{group}]overlay=0:0:enable='{enable}'{laid}");
            }
            else
            {
                graph.Append(';').Append(picture).Append(CultureInfo.InvariantCulture, $"[{input}:v]overlay=0:0:enable='{enable}'{laid}");
            }

            picture = laid;
        }

        return picture;
    }

    /// <summary>
    /// Each hidden group's track in <paramref name="folder"/>: for every stretch, a picture of the boxes showing (a mask
    /// for a blurred group, black boxes for a covered one), and a list that plays them in time.
    /// </summary>
    private static async Task WriteHiddenAsync(
        string folder, EditDecisionList edits, IReadOnlyList<HiddenGroup> groups, int width, int height, CancellationToken cancellationToken)
    {
        for (var group = 0; group < groups.Count; group++)
        {
            var mask = groups[group].Blur != null;
            byte[] Render(IReadOnlyList<int> items) => PictureLooksPainter.RenderBoxesPng(
                [.. items.Select(item => edits.Looks.Hidden[item].Area.ToPixels(width, height, even: true))], width, height, mask);
            var states = groups[group].States;
            var clearPng = await Task.Run(() => Render([]), cancellationToken).ConfigureAwait(false);
            var clear = await WritePictureAsync(folder, string.Format(CultureInfo.InvariantCulture, HIDDEN_CLEAR_FORMAT, group), clearPng, cancellationToken);
            List<string> names = [];
            for (var index = 0; index < states.Count; index++)
            {
                var items = states[index].Items;
                var png = items.Count == 0 ? null : await Task.Run(() => Render(items), cancellationToken).ConfigureAwait(false);
                names.Add(png == null ? clear : await WritePictureAsync(folder, string.Format(CultureInfo.InvariantCulture, HIDDEN_PICTURE_FORMAT, group, index), png, cancellationToken));
            }

            var list = OverlayTrack.ConcatList(states, (index, _) => names[index], clear);
            await File.WriteAllTextAsync(Path.Combine(folder, string.Format(CultureInfo.InvariantCulture, HIDDEN_LIST_FORMAT, group)), list, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary><paramref name="name"/> beside the overlay pictures.</summary>
    private static string TrackFile(IReadOnlyList<string> images, string name) => Path.Combine(Path.GetDirectoryName(images[0]) ?? string.Empty, name);

    /// <summary>True when the looks need the picture's size in pixels: anything but the fades.</summary>
    private static bool NeedsPictureSize(PictureLooks looks) =>
        looks.Hidden.Count > 0 || looks.Crop != null || looks.Captions.Count > 0 || looks.Marks.Count > 0 || looks.Zooms.Count > 0;

    /// <summary>
    /// Draws each caption, then each mark, to a picture the size of the cropped frame, in <paramref name="folder"/>, in
    /// order, and the tracks that lay runs of still ones over as one input (<see cref="OverlayTrack"/>). Returns the
    /// pictures' names in the folder, which ffmpeg runs in, so a few hundred of them still fit on a command line.
    /// </summary>
    private static async Task<(IReadOnlyList<string> Captions, IReadOnlyList<string> Marks)> WriteOverlaysAsync(
        EditDecisionList edits, Mp4StreamInfo info, VideoSaveOptions options, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var (width, height) = PictureLooksPainter.CroppedSize(info.Width!.Value, info.Height!.Value, edits.Looks, even: true);

        // Words are laid out on the shape saved to, when there is one; marks stay on the picture they point into.
        var (wordWidth, wordHeight) = options.Canvas ?? (width, height);
        var allCaptions = edits.Looks.Captions;
        List<string> captions = [];
        for (var index = 0; index < allCaptions.Count; index++)
        {
            var caption = allCaptions[index];
            var png = await Task.Run(() => PictureLooksPainter.RenderCaptionPng(caption, wordWidth, wordHeight), cancellationToken).ConfigureAwait(false);
            captions.Add(await WritePictureAsync(folder, string.Format(CultureInfo.InvariantCulture, CAPTION_FILE_FORMAT, index), png, cancellationToken));
        }

        List<string> marks = [];
        var region = edits.Looks.Crop ?? PictureRect.Whole;
        var allMarks = edits.Looks.Marks;
        for (var index = 0; index < allMarks.Count; index++)
        {
            var mark = allMarks[index];
            var png = await Task.Run(() => PictureLooksPainter.RenderMarkPng(mark, width, height, region), cancellationToken).ConfigureAwait(false);
            marks.Add(await WritePictureAsync(folder, string.Format(CultureInfo.InvariantCulture, MARK_FILE_FORMAT, index), png, cancellationToken));
        }

        var (captionLayers, markLayers) = PlanOverlays(edits, captions.Count, marks.Count);
        await WriteTracksAsync(
            folder, CAPTION_PREFIX, captionLayers, captions, items => PictureLooksPainter.RenderCaptionsPng([.. items.Select(item => allCaptions[item])], wordWidth, wordHeight), cancellationToken);
        await WriteTracksAsync(
            folder, MARK_PREFIX, markLayers, marks, items => PictureLooksPainter.RenderMarksPng([.. items.Select(item => allMarks[item])], width, height, region), cancellationToken);
        await WriteAlphaCommandsAsync(folder, CAPTION_PREFIX, captionLayers, item => Animated(edits, isText: true, allCaptions[item].Shown, allCaptions[item].Motion, default), cancellationToken);
        await WriteAlphaCommandsAsync(folder, MARK_PREFIX, markLayers, item => Animated(edits, isText: false, allMarks[item].Shown, allMarks[item].Motion, default), cancellationToken);
        return (captions, marks);
    }

    /// <summary>Each animated track's commands (<see cref="AlphaCommands"/>) in <paramref name="folder"/>.</summary>
    private static async Task WriteAlphaCommandsAsync(
        string folder,
        string prefix,
        IReadOnlyList<OverlayLayer> layers,
        Func<int, (TimeRange Span, LookMotion Motion, (double X, double Y) Centre)> itemOf,
        CancellationToken cancellationToken)
    {
        for (var layer = 0; layer < layers.Count; layer++)
        {
            if (layers[layer].IsAnimatedTrack)
            {
                var name = CommandsFile(prefix, layer);
                var commands = AlphaCommands([.. layers[layer].Items.Select(itemOf).Select(item => (item.Span, item.Motion))], Path.GetFileNameWithoutExtension(name));
                await File.WriteAllTextAsync(Path.Combine(folder, name), commands, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Each track's list in <paramref name="folder"/>, with a picture for every stretch where several of its items show
    /// together (<paramref name="render"/> draws them in order) and the clear picture between them.
    /// </summary>
    private static async Task WriteTracksAsync(
        string folder,
        string prefix,
        IReadOnlyList<OverlayLayer> layers,
        IReadOnlyList<string> pictures,
        Func<IReadOnlyList<int>, byte[]> render,
        CancellationToken cancellationToken)
    {
        if (!layers.Any(layer => layer.IsTrack))
        {
            return;
        }

        var clear = await WritePictureAsync(
            folder, string.Format(CultureInfo.InvariantCulture, CLEAR_PICTURE_FORMAT, prefix), await Task.Run(() => render([]), cancellationToken).ConfigureAwait(false), cancellationToken);
        for (var layer = 0; layer < layers.Count; layer++)
        {
            if (layers[layer].States is not { } states)
            {
                continue;
            }

            List<string> names = [];
            for (var index = 0; index < states.Count; index++)
            {
                var items = states[index].Items;
                if (items.Count == 0)
                {
                    names.Add(clear);
                }
                else if (items.Count == 1)
                {
                    names.Add(Path.GetFileName(pictures[items[0]]));
                }
                else
                {
                    var png = await Task.Run(() => render(items), cancellationToken).ConfigureAwait(false);
                    names.Add(await WritePictureAsync(folder, string.Format(CultureInfo.InvariantCulture, TRACK_PICTURE_FORMAT, prefix, layer, index), png, cancellationToken));
                }
            }

            var list = OverlayTrack.ConcatList(states, (index, _) => names[index], clear);
            var listName = string.Format(CultureInfo.InvariantCulture, TRACK_LIST_FORMAT, prefix, layer);
            await File.WriteAllTextAsync(Path.Combine(folder, listName), list, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Writes <paramref name="png"/> as <paramref name="name"/> in <paramref name="folder"/>; returns the name.</summary>
    private static async Task<string> WritePictureAsync(string folder, string name, byte[] png, CancellationToken cancellationToken)
    {
        await File.WriteAllBytesAsync(Path.Combine(folder, name), png, cancellationToken).ConfigureAwait(false);
        return name;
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
            cut.SourcePath, edits, cut.Info.HasAudio, encoder, cut.DestinationPath, cut.Options, cut.Info.Height, cut.Info.Width, cut.Captions, cut.Marks,
            SavedFrames.FpsFor(cut.Info.FramesPerSecond));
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
            line => ReportProgress(parser.Accept(line), cut.Edits.ResultDurationMs, cut.Progress),
            cut.OverlayFolder);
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
        IReadOnlyList<string> Marks,
        string? OverlayFolder);
}
