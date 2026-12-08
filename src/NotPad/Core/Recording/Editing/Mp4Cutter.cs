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
/// laid back over it) or covered (<c>drawbox</c>) while it shows, then the crop, then each caption, drawn beforehand
/// by <see cref="PictureLooksPainter"/> as a transparent picture the size of the cropped frame and laid over it while
/// it shows, so no font or text escaping is left to ffmpeg. The fades come last, picture and sound together.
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

    /// <summary>How far the written length may stray from the edit's: AAC priming and frame rounding, nothing more.</summary>
    private const long MIN_DURATION_TOLERANCE_MS = 200;
    private const double DURATION_TOLERANCE_RATIO = 0.05;

    /// <summary>How long the sound fades either side of a join: long enough to stop a click, too short to hear.</summary>
    internal const long FADE_MS = 20;

    /// <summary>A hidden area smaller than this, in pixels, is covered rather than blurred: there is nothing to blur.</summary>
    internal const int MIN_BLUR_PIXELS = 8;

    internal const string NO_PICTURE_SIZE_MESSAGE = "The video's picture size could not be read, so its picture cannot be changed.";

    /// <summary>The blur's reach against the picture's height: twenty pixels on a 1080-line picture.</summary>
    private const int BLUR_HEIGHT_DIVISOR = 54;
    private const int MIN_BLUR_RADIUS = 4;
    private const string CAPTION_FOLDER = "notpad-captions";
    private const string CAPTION_FILE_FORMAT = "caption-{0}.png";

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

            var captionFolder = edits.Looks.Captions.Count > 0
                ? Path.Combine(Path.GetTempPath(), CAPTION_FOLDER, Guid.NewGuid().ToString("N"))
                : null;
            Mp4CutResult result;
            try
            {
                var captions = captionFolder == null ? [] : await WriteCaptionsAsync(edits, info, captionFolder, cancellationToken);
                var cut = new CutJob(ffmpegPath, sourcePath, edits, options, info, destinationPath, progress, captions);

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
                + $"Captions={edits.Looks.Captions.Count} FadeIn={edits.Looks.FadeIn} FadeOut={edits.Looks.FadeOut} Quality={options.Quality} Size={options.Size} WithoutSound={options.WithoutSound} "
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
        IReadOnlyList<string>? captionImages = null)
    {
        var choices = options ?? VideoSaveOptions.Default;
        var withAudio = hasAudio && !choices.WithoutSound;
        StringBuilder graph = new();
        StringBuilder concatInputs = new();
        for (var index = 0; index < edits.Kept.Count; index++)
        {
            var range = edits.Kept[index];
            var start = FfmpegProcess.Seconds(range.StartMs);
            var end = FfmpegProcess.Seconds(range.EndMs);
            graph.Append(CultureInfo.InvariantCulture, $"[0:v]trim=start={start}:end={end},setpts=PTS-STARTPTS[v{index}];");
            concatInputs.Append(CultureInfo.InvariantCulture, $"[v{index}]");
            if (withAudio)
            {
                graph.Append(CultureInfo.InvariantCulture, $"[0:a]atrim=start={start}:end={end},asetpts=PTS-STARTPTS")
                    .Append(Fades(range, edits.SourceDurationMs))
                    .Append(CultureInfo.InvariantCulture, $"[a{index}];");
                concatInputs.Append(CultureInfo.InvariantCulture, $"[a{index}]");
            }
        }

        // One concat even for one range keeps a single code path; the pad makes odd sizes legal for H.264.
        var audioAfter = withAudio ? AudioAfterJoin(edits) : [];
        var audio = withAudio ? 1 : 0;
        graph.Append(concatInputs)
            .Append(CultureInfo.InvariantCulture, $"concat=n={edits.Kept.Count}:v=1:a={audio}[vc]")
            .Append(!withAudio ? string.Empty : audioAfter.Count > 0 ? "[ac]" : "[a]");
        if (audioAfter.Count > 0)
        {
            graph.Append(";[ac]").AppendJoin(',', audioAfter).Append("[a]");
        }

        var captions = captionImages ?? [];
        var picture = AppendLooks(graph, edits, sourceWidth, sourceHeight, captions.Count);
        var shownHeight = edits.Looks.Crop is { } crop && sourceWidth is > 0 && sourceHeight is > 0
            ? crop.ToPixels(sourceWidth.Value, sourceHeight.Value, even: true).Height
            : sourceHeight;
        graph.Append(';').Append(picture);
        if (choices.TargetHeight(shownHeight) is { } targetHeight)
        {
            graph.Append(CultureInfo.InvariantCulture, $"scale=-2:{targetHeight},");
        }

        graph.Append(FfmpegArgumentsBuilder.EVEN_DIMENSIONS_FILTER).Append("[v]");

        List<string> inputs = ["-y", "-i", sourcePath];
        foreach (var image in captions)
        {
            inputs.AddRange(["-i", image]);
        }

        List<string> arguments = [.. FfmpegProcess.Quiet([.. inputs, "-filter_complex", graph.ToString(), "-map", "[v]"])];
        if (withAudio)
        {
            arguments.AddRange(["-map", "[a]"]);
        }

        arguments.AddRange(["-c:v", encoder]);
        arguments.AddRange(encoder == FfmpegArgumentsBuilder.LIBX264
            ? ["-preset", choices.Quality == SaveQuality.Best ? VideoSaveOptions.BEST_PRESET : FfmpegArgumentsBuilder.SOFTWARE_PRESET, "-crf", choices.Crf]
            : FfmpegArgumentsBuilder.EncoderTuning(encoder, TUNING_FPS));
        arguments.AddRange(["-pix_fmt", FfmpegArgumentsBuilder.PixelFormat(encoder)]);
        if (withAudio)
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
    /// The fades on one kept part's sound: in at its start unless it starts the recording, out at its end unless it ends
    /// it. Each is at most half the part, so a very short part still fades both ways.
    /// </summary>
    private static string Fades(TimeRange range, long sourceDurationMs)
    {
        var fadeMs = Math.Min(FADE_MS, range.LengthMs / 2);
        if (fadeMs <= 0)
        {
            return string.Empty;
        }

        StringBuilder fades = new();
        var length = FfmpegProcess.Seconds(fadeMs);
        if (range.StartMs > 0)
        {
            fades.Append(CultureInfo.InvariantCulture, $",afade=t=in:st=0:d={length}");
        }

        if (range.EndMs < sourceDurationMs)
        {
            fades.Append(CultureInfo.InvariantCulture, $",afade=t=out:st={FfmpegProcess.Seconds(range.LengthMs - fadeMs)}:d={length}");
        }

        return fades.ToString();
    }

    /// <summary>What the joined sound goes through: silence over the muted stretches, then the fades in and out.</summary>
    private static List<string> AudioAfterJoin(EditDecisionList edits)
    {
        List<string> filters = [];
        var muted = edits.MutedInResult();
        if (muted.Count > 0)
        {
            filters.Add($"volume=volume=0:enable='{Enable(muted)}'");
        }

        var fadeMs = PictureLooks.FadeLengthMs(edits.ResultDurationMs);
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
    /// The picture's looks, after the join: hidden areas, the crop, captions (inputs 1, 2… in order), then the fades.
    /// Returns the label of the picture they leave, <c>[vc]</c> itself when there are none.
    /// </summary>
    private static string AppendLooks(StringBuilder graph, EditDecisionList edits, int? sourceWidth, int? sourceHeight, int captionImages)
    {
        var looks = edits.Looks;
        var picture = "[vc]";
        var step = 0;
        string Next() => string.Create(CultureInfo.InvariantCulture, $"[p{step++}]");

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
        }

        for (var index = 0; index < Math.Min(captionImages, looks.Captions.Count); index++)
        {
            var shown = edits.InResult(looks.Captions[index].Shown);
            if (shown.Count == 0)
            {
                continue;
            }

            var next = Next();
            graph.Append(';').Append(picture)
                .Append(CultureInfo.InvariantCulture, $"[{index + 1}:v]overlay=0:0:enable='{Enable(shown)}'{next}");
            picture = next;
        }

        var fadeMs = PictureLooks.FadeLengthMs(edits.ResultDurationMs);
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
    private static bool NeedsPictureSize(PictureLooks looks) => looks.Hidden.Count > 0 || looks.Crop != null || looks.Captions.Count > 0;

    /// <summary>Draws each caption to a picture the size of the cropped frame, in <paramref name="folder"/>, in order.</summary>
    private static async Task<IReadOnlyList<string>> WriteCaptionsAsync(
        EditDecisionList edits, Mp4StreamInfo info, string folder, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(folder);
        var (width, height) = PictureLooksPainter.CroppedSize(info.Width!.Value, info.Height!.Value, edits.Looks, even: true);
        List<string> paths = [];
        for (var index = 0; index < edits.Looks.Captions.Count; index++)
        {
            var caption = edits.Looks.Captions[index];
            var png = await Task.Run(() => PictureLooksPainter.RenderCaptionPng(caption, width, height), cancellationToken).ConfigureAwait(false);
            var path = Path.Combine(folder, string.Format(CultureInfo.InvariantCulture, CAPTION_FILE_FORMAT, index));
            await File.WriteAllBytesAsync(path, png, cancellationToken).ConfigureAwait(false);
            paths.Add(path);
        }

        return paths;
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

    private async Task<Mp4CutResult> RunAsync(CutJob cut, string encoder, CancellationToken cancellationToken)
    {
        var edits = cut.Edits;
        FfmpegProgressParser parser = new();
        FfmpegRunResult run;
        try
        {
            run = await FfmpegProcess.RunAsync(
                cut.FfmpegPath,
                BuildArguments(
                    cut.SourcePath, edits, cut.Info.HasAudio, encoder, cut.DestinationPath, cut.Options, cut.Info.Height, cut.Info.Width, cut.Captions),
                TimeSpan.FromMinutes(TIMEOUT_MINUTES),
                null,
                FfmpegProcess.DEFAULT_STDERR_TAIL_CHARS,
                cancellationToken,
                line => ReportProgress(parser.Accept(line), edits.ResultDurationMs, cut.Progress));
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            log.Warn($"Mp4Cutter - ffmpeg could not start. Reason={exception.Message}");
            return Mp4CutResult.Failed(Mp4CutFailure.NoFfmpeg, exception.Message);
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

    /// <summary>The written picture size: the source's, or scaled to the size chosen, grown to even either way.</summary>
    private static (int Width, int Height) WrittenSize(CutJob cut)
    {
        if (cut.Info is not { Width: { } sourceWidth, Height: { } sourceHeight })
        {
            return (EvenUp(cut.Info.Width), EvenUp(cut.Info.Height));
        }

        var (width, height) = PictureLooksPainter.CroppedSize(sourceWidth, sourceHeight, cut.Edits.Looks, even: true);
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
        IReadOnlyList<string> Captions);
}
