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
            var cut = new CutJob(ffmpegPath, sourcePath, edits, options, info, destinationPath, progress);

            var result = await RunAsync(cut, encoder, cancellationToken);
            if (result.Failure == Mp4CutFailure.FfmpegFailed && encoder != FfmpegArgumentsBuilder.LIBX264)
            {
                // The fallback stays with this cut: a hardware encoder can fail one file (its size, its sessions in use)
                // and still be right for recording, so the shared encoder choice is left alone.
                log.Warn($"Mp4Cutter - hardware encode failed, retrying in software. Encoder={encoder}");
                encoder = FfmpegArgumentsBuilder.LIBX264;
                result = await RunAsync(cut, encoder, cancellationToken);
            }

            log.Info(
                $"Mp4Cutter - Cut - Ranges={edits.Kept.Count} ResultMs={edits.ResultDurationMs} Encoder={encoder} "
                + $"Audio={info.HasAudio} Muted={edits.Muted.Count} Quality={options.Quality} Size={options.Size} WithoutSound={options.WithoutSound} "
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
        int? sourceHeight = null)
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
        var muted = withAudio ? edits.MutedInResult() : [];
        var audio = withAudio ? 1 : 0;
        graph.Append(concatInputs)
            .Append(CultureInfo.InvariantCulture, $"concat=n={edits.Kept.Count}:v=1:a={audio}[vc]")
            .Append(!withAudio ? string.Empty : muted.Count > 0 ? "[ac]" : "[a]");
        if (muted.Count > 0)
        {
            graph.Append(";[ac]").Append(MuteFilter(muted)).Append("[a]");
        }

        graph.Append(";[vc]");
        if (choices.TargetHeight(sourceHeight) is { } targetHeight)
        {
            graph.Append(CultureInfo.InvariantCulture, $"scale=-2:{targetHeight},");
        }

        graph.Append(FfmpegArgumentsBuilder.EVEN_DIMENSIONS_FILTER).Append("[v]");

        List<string> arguments = [.. FfmpegProcess.Quiet("-y", "-i", sourcePath, "-filter_complex", graph.ToString(), "-map", "[v]")];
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

    /// <summary>Silence over each muted stretch of the joined sound: <c>volume=0</c>, on only between their ends.</summary>
    private static string MuteFilter(IReadOnlyList<TimeRange> muted)
    {
        StringBuilder enable = new();
        foreach (var range in muted)
        {
            if (enable.Length > 0)
            {
                enable.Append('+');
            }

            enable.Append(CultureInfo.InvariantCulture, $"between(t,{FfmpegProcess.Seconds(range.StartMs)},{FfmpegProcess.Seconds(range.EndMs)})");
        }

        return $"volume=volume=0:enable='{enable}'";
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
                BuildArguments(cut.SourcePath, edits, cut.Info.HasAudio, encoder, cut.DestinationPath, cut.Options, cut.Info.Height),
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
        if (cut.Options.TargetHeight(cut.Info.Height) is { } target && cut.Info is { Width: { } width, Height: { } height })
        {
            return (VideoSaveOptions.ScaledWidth(width, height, target), EvenUp(target));
        }

        return (EvenUp(cut.Info.Width), EvenUp(cut.Info.Height));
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
        IProgress<double>? Progress);
}
