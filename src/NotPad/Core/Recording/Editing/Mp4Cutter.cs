using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace NotPad.Core.Recording.Editing;

/// <summary>Why an MP4 cut produced nothing, so the user is told the real reason.</summary>
internal enum Mp4CutFailure
{
    None = 0,
    NoFfmpeg = 1,
    Cancelled = 2,
    TimedOut = 3,
    FfmpegFailed = 4,
    OutputInvalid = 5,
    FileError = 6,
    NothingToSave = 7
}

/// <summary>How an MP4 cut ended. <see cref="DurationMs"/> is the written file's length when it succeeded.</summary>
internal sealed record Mp4CutResult(Mp4CutFailure Failure, string? Detail, long DurationMs)
{
    public bool Succeeded => Failure == Mp4CutFailure.None;

    public static Mp4CutResult Failed(Mp4CutFailure failure, string? detail) => new(failure, detail, 0);
}

/// <summary>
/// Re-encodes the kept parts of an MP4 into a new one. Frame-accurate, unlike a stream copy (which can only start on
/// a keyframe, up to two seconds early); audio is kept and cut with the video.
/// </summary>
/// <remarks>
/// <para>
/// One filter graph trims each kept range of the video (and audio, when there is any) and concatenates them, so the
/// whole edit is a single ffmpeg run with one progress stream. The encoder is the one recording uses; a hardware
/// encoder that fails is retried once with libx264 before the cut is reported as failed.
/// </para>
/// <para>
/// The result is checked by reading its boxes, not the exit code, and anything that fails is deleted: a cut never
/// leaves a half-written file behind.
/// </para>
/// </remarks>
internal sealed class Mp4Cutter(FfmpegCapabilities capabilities, ILogSink log)
{
    /// <summary>How long one cut may take before it is abandoned: a 600 s recording re-encodes far faster.</summary>
    private const int TIMEOUT_MINUTES = 30;

    /// <summary>The keyframe spacing assumed for hardware tuning: the recorder's two-second GOP at 30 fps.</summary>
    private const int TUNING_FPS = 30;
    private const string SOFTWARE_PRESET = "veryfast";
    private const string SOFTWARE_CRF = "20";
    private const string AUDIO_BITRATE = "128k";
    private const string EVEN_PAD_FILTER = "pad=ceil(iw/2)*2:ceil(ih/2)*2";
    private const string SECONDS_FORMAT = "0.###";
    private const double MILLISECONDS_PER_SECOND = 1_000;
    private const long MICROSECONDS_PER_MILLISECOND = 1_000;

    /// <summary>How far the written length may stray from the edit's: AAC priming and frame rounding, nothing more.</summary>
    private const long MIN_DURATION_TOLERANCE_MS = 200;
    private const double DURATION_TOLERANCE_RATIO = 0.05;

    /// <summary>Writes the kept ranges of <paramref name="sourcePath"/> to <paramref name="destinationPath"/> (an MP4, whatever its extension).</summary>
    public async Task<Mp4CutResult> CutAsync(
        string ffmpegPath,
        string sourcePath,
        EditDecisionList edits,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var reason = edits.Validate();
        if (reason != null)
        {
            return Mp4CutResult.Failed(Mp4CutFailure.NothingToSave, reason);
        }

        var clock = Stopwatch.StartNew();
        Mp4CutResult result;
        try
        {
            var info = await Mp4Probe.ProbeAsync(ffmpegPath, sourcePath, log, cancellationToken);
            var encoder = await capabilities.GetEncoderAsync(ffmpegPath, cancellationToken);

            result = await RunAsync(ffmpegPath, sourcePath, edits, info.HasAudio, encoder, destinationPath, progress, cancellationToken);
            if (result.Failure == Mp4CutFailure.FfmpegFailed && encoder != FfmpegArgumentsBuilder.LIBX264)
            {
                log.Warn($"Mp4Cutter - hardware encode failed, retrying in software. Encoder={encoder}");
                encoder = FfmpegArgumentsBuilder.LIBX264;
                result = await RunAsync(ffmpegPath, sourcePath, edits, info.HasAudio, encoder, destinationPath, progress, cancellationToken);
            }

            log.Info(
                $"Mp4Cutter - Cut - Ranges={edits.Kept.Count} ResultMs={edits.ResultDurationMs} Encoder={encoder} "
                + $"Audio={info.HasAudio} Outcome={result.Failure} ElapsedMs={(long)clock.Elapsed.TotalMilliseconds}");
        }
        catch (OperationCanceledException)
        {
            result = Mp4CutResult.Failed(Mp4CutFailure.Cancelled, null);
        }

        if (!result.Succeeded)
        {
            TryDelete(destinationPath);
        }

        return result;
    }

    /// <summary>The ffmpeg arguments for a cut, exposed for tests (no process started).</summary>
    internal static IReadOnlyList<string> BuildArguments(
        string sourcePath, EditDecisionList edits, bool hasAudio, string encoder, string destinationPath)
    {
        StringBuilder graph = new();
        StringBuilder concatInputs = new();
        for (var index = 0; index < edits.Kept.Count; index++)
        {
            var range = edits.Kept[index];
            var start = Seconds(range.StartMs);
            var end = Seconds(range.EndMs);
            graph.Append(CultureInfo.InvariantCulture, $"[0:v]trim=start={start}:end={end},setpts=PTS-STARTPTS[v{index}];");
            concatInputs.Append(CultureInfo.InvariantCulture, $"[v{index}]");
            if (hasAudio)
            {
                graph.Append(CultureInfo.InvariantCulture, $"[0:a]atrim=start={start}:end={end},asetpts=PTS-STARTPTS[a{index}];");
                concatInputs.Append(CultureInfo.InvariantCulture, $"[a{index}]");
            }
        }

        // One concat even for one range keeps a single code path; the pad makes odd sizes legal for H.264.
        var audio = hasAudio ? 1 : 0;
        graph.Append(concatInputs)
            .Append(CultureInfo.InvariantCulture, $"concat=n={edits.Kept.Count}:v=1:a={audio}[vc]")
            .Append(hasAudio ? "[a]" : string.Empty)
            .Append(";[vc]").Append(EVEN_PAD_FILTER).Append("[v]");

        List<string> arguments = ["-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", sourcePath, "-filter_complex", graph.ToString(), "-map", "[v]"];
        if (hasAudio)
        {
            arguments.AddRange(["-map", "[a]"]);
        }

        arguments.AddRange(["-c:v", encoder]);
        arguments.AddRange(encoder == FfmpegArgumentsBuilder.LIBX264
            ? ["-preset", SOFTWARE_PRESET, "-crf", SOFTWARE_CRF]
            : FfmpegArgumentsBuilder.EncoderTuning(encoder, TUNING_FPS));
        arguments.AddRange(["-pix_fmt", FfmpegArgumentsBuilder.PixelFormat(encoder)]);
        if (hasAudio)
        {
            arguments.AddRange(["-c:a", "aac", "-b:a", AUDIO_BITRATE]);
        }

        arguments.AddRange(["-movflags", "+faststart", "-progress", "pipe:1", "-nostats", "-f", "mp4", destinationPath]);
        return arguments;
    }

    private async Task<Mp4CutResult> RunAsync(
        string ffmpegPath,
        string sourcePath,
        EditDecisionList edits,
        bool hasAudio,
        string encoder,
        string destinationPath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        FfmpegRunResult run;
        try
        {
            await using ProgressSink sink = new(edits.ResultDurationMs, progress);
            run = await FfmpegProcess.RunAsync(
                ffmpegPath,
                BuildArguments(sourcePath, edits, hasAudio, encoder, destinationPath),
                TimeSpan.FromMinutes(TIMEOUT_MINUTES),
                sink,
                cancellationToken);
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
            var layout = Mp4BoxInspector.Inspect(destinationPath);
            var tolerance = Math.Max(MIN_DURATION_TOLERANCE_MS, (long)(edits.ResultDurationMs * DURATION_TOLERANCE_RATIO));
            if (!layout.HasMoov || Math.Abs(layout.DurationMs - edits.ResultDurationMs) > tolerance)
            {
                log.Warn($"Mp4Cutter - output does not match the edit. HasMoov={layout.HasMoov} DurationMs={layout.DurationMs} ExpectedMs={edits.ResultDurationMs}");
                return Mp4CutResult.Failed(Mp4CutFailure.OutputInvalid, null);
            }

            progress?.Report(1);
            return new Mp4CutResult(Mp4CutFailure.None, null, layout.DurationMs);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"Mp4Cutter - output unreadable. Reason={exception.Message}");
            return Mp4CutResult.Failed(Mp4CutFailure.FileError, exception.Message);
        }
    }

    private static string Seconds(long milliseconds) =>
        (milliseconds / MILLISECONDS_PER_SECOND).ToString(SECONDS_FORMAT, CultureInfo.InvariantCulture);

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"Mp4Cutter - failed output not removed. File={Path.GetFileName(path)} Reason={exception.Message}");
        }
    }

    /// <summary>ffmpeg's stdout, read as <c>-progress</c> lines and turned into a fraction of the result's length.</summary>
    private sealed class ProgressSink(long resultDurationMs, IProgress<double>? progress) : Stream
    {
        private readonly FfmpegProgressParser _parser = new();
        private readonly StringBuilder _line = new();

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            foreach (var character in Encoding.ASCII.GetString(buffer, offset, count))
            {
                if (character != '\n')
                {
                    _line.Append(character);
                    continue;
                }

                var snapshot = _parser.Accept(_line.ToString());
                _line.Clear();
                if (snapshot is { } value && progress != null && resultDurationMs > 0)
                {
                    progress.Report(Math.Clamp((double)value.OutTimeUs / MICROSECONDS_PER_MILLISECOND / resultDurationMs, 0, 1));
                }
            }
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
