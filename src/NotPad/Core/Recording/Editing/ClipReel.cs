using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// The working video of an edit with clips: the recording and every clip added after it, each made alike (one picture
/// size, frame rate and sound format) and joined end to end, so the editor previews, plays and saves it as one video.
/// </summary>
/// <remarks>
/// Each stretch is made once, into its own file in the edit's work folder, and kept there: the joined video is only a
/// copy of the stretches one after another, cheap to make again for any set of clips (undo, redo, a project reopened).
/// A picture that is not the recording's shape is fitted inside it over a blurred, darkened copy of itself, rather than
/// stretched or edged in black.
/// </remarks>
internal static class ClipReel
{
    /// <summary>How long a picture added as a clip shows: long enough to read, short enough to trim.</summary>
    public const long PICTURE_MS = 5_000;

    /// <summary>The shortest clip taken: anything shorter is a blink, not a clip.</summary>
    public const long MIN_CLIP_MS = 250;

    /// <summary>The frame rate every stretch is made at: the recorder's own.</summary>
    internal const int FPS = 30;

    internal const string RECORDING_SEGMENT = "recording.mp4";
    internal const string NOT_A_CLIP_MESSAGE = "That file could not be read as a video or a picture.";
    internal const string CLIP_TOO_SHORT_MESSAGE = "That video is too short to add as a clip.";
    internal const string CLIP_FAILED_MESSAGE = "The clip could not be added: ";

    private const string SEGMENT_PREFIX = "clip-";
    private const string REEL_PREFIX = "reel-";
    private const string MP4_EXTENSION = ".mp4";
    private const string LIST_EXTENSION = ".txt";
    private const string CRF = "18";
    private const string AUDIO_BITRATE = "192k";
    private const int SAMPLE_RATE = 48_000;
    private const int MAKE_TIMEOUT_MINUTES = 30;
    private const int JOIN_TIMEOUT_MINUTES = 10;

    /// <summary>The blurred fill behind a picture of another shape: how soft and how dark.</summary>
    private const string FILL_BLUR = "boxblur=luma_radius=min(h\\,w)/20:luma_power=2:chroma_radius=min(cw\\,ch)/20:chroma_power=1";
    private const string FILL_SHADE = "eq=brightness=-0.12:saturation=0.9";

    /// <summary>Shapes closer than this are taken as the same, so a picture a pixel off is scaled, not fitted.</summary>
    private const double SAME_SHAPE = 0.01;

    /// <summary>
    /// One join at a time: the frames being opened and a save can both ask for the same working video, and two ffmpegs
    /// writing one file leave it broken.
    /// </summary>
    private static readonly SemaphoreSlim _joining = new(1, 1);

    /// <summary>
    /// The filters that fit the picture they follow inside <paramref name="width"/> × <paramref name="height"/>, over a
    /// blurred, darkened copy of itself filling the rest, ending in a comma so more filters can follow. Labels start
    /// with <paramref name="prefix"/>, so the chain can sit in any graph.
    /// </summary>
    internal static string FitOverBlur(int width, int height, string prefix)
    {
        var size = string.Create(CultureInfo.InvariantCulture, $"{width}:{height}");
        return $"split=2[{prefix}fb][{prefix}ff];[{prefix}fb]scale={size}:force_original_aspect_ratio=increase,crop={size},{FILL_BLUR},{FILL_SHADE}[{prefix}fill];"
            + $"[{prefix}ff]scale={size}:force_original_aspect_ratio=decrease:flags=lanczos[{prefix}fit];[{prefix}fill][{prefix}fit]overlay=(W-w)/2:(H-h)/2,";
    }

    /// <summary>A new stretch's file name, for a clip that is not made yet.</summary>
    public static string NewSegmentName() => SEGMENT_PREFIX + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) + MP4_EXTENSION;

    /// <summary>The joined video's file name for these stretches: the same stretches always give the same name.</summary>
    public static string ReelName(IReadOnlyList<string> segments)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', segments)));
        return REEL_PREFIX + Convert.ToHexString(hash, 0, 8).ToLowerInvariant() + MP4_EXTENSION;
    }

    /// <summary>The stretches of an edit's working video, in order: the recording's, then each clip's.</summary>
    /// <summary>
    /// True when <paramref name="edits"/> is previewed and saved from the working video rather than the recording itself:
    /// with clips, and for a .nxrec (<paramref name="isRecording"/>), which has no sound of its own, with music or a voice-over.
    /// </summary>
    public static bool NeedsWorkingVideo(EditDecisionList edits, bool isRecording) => edits.Clips.Count > 0 || (isRecording && (edits.Music != null || edits.Voices.Count > 0));

    public static IReadOnlyList<string> SegmentsOf(EditDecisionList edits) => [RECORDING_SEGMENT, .. edits.Clips.Select(clip => clip.Segment)];

    /// <summary>
    /// The ffmpeg arguments that make one stretch: <paramref name="inputPath"/> fitted to
    /// <paramref name="width"/> × <paramref name="height"/> at <see cref="FPS"/>, with stereo sound (silence when it has
    /// none), exactly <paramref name="lengthMs"/> long, from <paramref name="startMs"/> of a video. A picture is shown
    /// still for that long.
    /// </summary>
    internal static IReadOnlyList<string> SegmentArguments(
        string inputPath, bool isPicture, bool hasAudio, (int Width, int Height)? inputSize, int width, int height, long lengthMs, string outputPath, long startMs = 0)
    {
        var length = FfmpegProcess.Seconds(lengthMs);
        List<string> arguments = isPicture
            ? ["-y", "-loop", "1", "-framerate", FPS.ToString(CultureInfo.InvariantCulture), "-t", length, "-i", inputPath]
            : startMs > 0 ? ["-y", "-ss", FfmpegProcess.Seconds(startMs), "-i", inputPath] : ["-y", "-i", inputPath];
        var sound = hasAudio && !isPicture ? "0:a:0" : "1:a";
        if (!hasAudio || isPicture)
        {
            arguments.AddRange(["-f", "lavfi", "-t", length, "-i", string.Create(CultureInfo.InvariantCulture, $"anullsrc=r={SAMPLE_RATE}:cl=stereo")]);
        }

        var size = string.Create(CultureInfo.InvariantCulture, $"{width}:{height}");
        var sameShape = inputSize is { Width: > 0, Height: > 0 } input
            && Math.Abs(((double)input.Width / input.Height) - ((double)width / height)) < SAME_SHAPE * width / height;
        var picture = sameShape
            ? $"[0:v]scale={size}:flags=lanczos,setsar=1"
            : "[0:v]" + FitOverBlur(width, height, "c") + "setsar=1";
        var graph = $"{picture},fps={FPS},format=yuv420p[v];"
            + string.Create(CultureInfo.InvariantCulture, $"[{sound}]aformat=sample_fmts=fltp:sample_rates={SAMPLE_RATE}:channel_layouts=stereo,apad[a]");
        arguments.AddRange(
        [
            "-filter_complex", graph, "-map", "[v]", "-map", "[a]", "-t", length,
            "-c:v", FfmpegArgumentsBuilder.LIBX264, "-preset", FfmpegArgumentsBuilder.SOFTWARE_PRESET, "-crf", CRF,
            "-g", FPS.ToString(CultureInfo.InvariantCulture), "-pix_fmt", "yuv420p",
            "-c:a", FfmpegArgumentsBuilder.AUDIO_CODEC, "-b:a", AUDIO_BITRATE, "-ar", SAMPLE_RATE.ToString(CultureInfo.InvariantCulture), "-ac", "2",
            "-movflags", "+faststart", "-progress", "pipe:1", "-nostats", "-f", "mp4", outputPath
        ]);
        return FfmpegProcess.Quiet([.. arguments]);
    }

    /// <summary>
    /// Makes one stretch from <paramref name="inputPath"/> (a video, or a picture when <paramref name="isPicture"/>),
    /// <paramref name="lengthMs"/> long, or the video's own length when null; from <paramref name="startMs"/> of a video.
    /// Returns how long the stretch is.
    /// </summary>
    /// <exception cref="RecordingEditException">The file is not a video or picture ffmpeg can read, too short, or ffmpeg failed.</exception>
    public static async Task<long> MakeSegmentAsync(
        string ffmpegPath,
        string inputPath,
        bool isPicture,
        int width,
        int height,
        long? lengthMs,
        string outputPath,
        ILogSink log,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        long startMs = 0)
    {
        var info = await Mp4Probe.ProbeAsync(ffmpegPath, inputPath, log, cancellationToken).ConfigureAwait(false);
        if (info.Width is not > 0 || info.Height is not > 0)
        {
            throw new RecordingEditException(NOT_A_CLIP_MESSAGE);
        }

        var length = lengthMs;
        if (!isPicture)
        {
            var sound = await Mp4Probe.ProbeSoundAsync(ffmpegPath, inputPath, log, cancellationToken).ConfigureAwait(false);
            length ??= sound.DurationMs;
        }

        if (length is not { } wanted || wanted < MIN_CLIP_MS)
        {
            throw new RecordingEditException(length == null ? NOT_A_CLIP_MESSAGE : CLIP_TOO_SHORT_MESSAGE);
        }

        FfmpegProgressParser parser = new();
        var run = await FfmpegProcess.RunAsync(
            ffmpegPath,
            SegmentArguments(inputPath, isPicture, info.HasAudio, (info.Width.Value, info.Height.Value), width, height, wanted, outputPath, startMs),
            TimeSpan.FromMinutes(MAKE_TIMEOUT_MINUTES),
            null,
            FfmpegProcess.DEFAULT_STDERR_TAIL_CHARS,
            cancellationToken,
            line =>
            {
                if (parser.Accept(line) is { } snapshot && progress != null)
                {
                    progress.Report(Math.Clamp(snapshot.OutTimeUs / 1_000d / wanted, 0, 1));
                }
            }).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!run.Succeeded)
        {
            TryDelete(outputPath, log);
            log.Warn($"ClipReel - stretch not made. ExitCode={run.ExitCode} TimedOut={run.TimedOut} Error={run.StderrTail.Trim()}");
            throw new RecordingEditException(CLIP_FAILED_MESSAGE + (run.TimedOut ? "it took too long." : run.StderrTail.Trim()));
        }

        log.Info($"ClipReel - stretch made. LengthMs={wanted} Picture={isPicture} Size={width}x{height} File={Path.GetFileName(outputPath)}");
        return wanted;
    }

    /// <summary>
    /// The working video for <paramref name="segments"/> (file names in <paramref name="folder"/>, in order): joined
    /// once and kept, so asking again for the same stretches costs nothing. Returns its full path.
    /// </summary>
    /// <exception cref="RecordingEditException">A stretch is missing or ffmpeg could not join them.</exception>
    public static async Task<string> JoinAsync(string ffmpegPath, string folder, IReadOnlyList<string> segments, ILogSink log, CancellationToken cancellationToken)
    {
        var reel = Path.Combine(folder, ReelName(segments));
        if (File.Exists(reel))
        {
            return reel;
        }

        StringBuilder list = new();
        foreach (var segment in segments)
        {
            var path = Path.Combine(folder, segment);
            if (!File.Exists(path))
            {
                throw new RecordingEditException(CLIP_FAILED_MESSAGE + "a part of the video is missing from the edit's folder.");
            }

            list.Append("file '").Append(path.Replace("\\", "/", StringComparison.Ordinal).Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
        }

        await _joining.WaitAsync(cancellationToken).ConfigureAwait(false);
        var listPath = Path.ChangeExtension(reel, LIST_EXTENSION);
        var staging = reel + ".part";
        try
        {
            // Joined while this one waited its turn.
            if (File.Exists(reel))
            {
                return reel;
            }

            await File.WriteAllTextAsync(listPath, list.ToString(), cancellationToken).ConfigureAwait(false);
            var run = await FfmpegProcess.RunAsync(
                ffmpegPath,
                FfmpegProcess.Quiet("-y", "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy", "-movflags", "+faststart", "-f", "mp4", staging),
                TimeSpan.FromMinutes(JOIN_TIMEOUT_MINUTES),
                null,
                cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!run.Succeeded)
            {
                log.Warn($"ClipReel - not joined. ExitCode={run.ExitCode} Error={run.StderrTail.Trim()}");
                throw new RecordingEditException(CLIP_FAILED_MESSAGE + run.StderrTail.Trim());
            }

            File.Move(staging, reel, overwrite: true);
            log.Info($"ClipReel - joined. Stretches={segments.Count} File={Path.GetFileName(reel)}");
            return reel;
        }
        finally
        {
            TryDelete(listPath, log);
            TryDelete(staging, log);
            _joining.Release();
        }
    }

    /// <summary>
    /// Deletes the joined videos in <paramref name="folder"/> other than <paramref name="keep"/>, and the stretches no
    /// edit in <paramref name="inUse"/> needs; one still open elsewhere stays until next time.
    /// </summary>
    public static void Tidy(string folder, IEnumerable<string> keep, IReadOnlySet<string> inUse, ILogSink log)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        HashSet<string> kept = new(keep, StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(folder, "*" + MP4_EXTENSION))
        {
            var name = Path.GetFileName(path);
            var isReel = name.StartsWith(REEL_PREFIX, StringComparison.Ordinal);
            var isClip = name.StartsWith(SEGMENT_PREFIX, StringComparison.Ordinal);
            if ((isReel && !kept.Contains(name)) || (isClip && !inUse.Contains(name)))
            {
                TryDelete(path, log);
            }
        }
    }

    /// <summary>Deletes a file of the edit's own folder; one that cannot go now is left for the next tidy.</summary>
    private static void TryDelete(string path, ILogSink log)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"ClipReel - file left for later. File={Path.GetFileName(path)} Reason={exception.Message}");
        }
    }
}
