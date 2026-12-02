using System.Diagnostics;
using System.Globalization;

namespace NotPad.Core.Recording;

/// <summary>Turns a crash-safe fragmented recording into a progressive MP4 that every player can seek.</summary>
/// <remarks>
/// <para>
/// Recording writes <c>+frag_keyframe+empty_moov</c> so that a crash loses at most the last
/// fragment. The price is a file whose <c>moov</c> says "duration 0": Windows' player and Explorer
/// show no length, and seeking walks every fragment. A stream-copy remux with <c>+faststart</c>
/// fixes both in about 100 ms for 24 MB, so it is done at stop rather than giving up the crash safety.
/// </para>
/// <para>
/// Each step is checked by reading the result's boxes, not by trusting the exit code: a remux
/// whose audio stream never delivered exits 0 with a zero-length movie. The fallbacks run from
/// best to worst (video only, then the fragmented original), and only a file with no movie at all
/// is reported as unreadable. Never throws for an ffmpeg failure and never deletes the source.
/// </para>
/// </remarks>
internal static class Mp4Finalizer
{
    /// <summary>Generous: the measured remux is 99 ms for 24 MB; this is for a slow disk and a cold cache.</summary>
    private const int BASE_TIMEOUT_MS = 15_000;

    /// <summary>A further second of timeout per 100 MB, so a 2 GB recording gets 35 s rather than the base.</summary>
    private const long BYTES_PER_EXTRA_SECOND = 100L * 1024 * 1024;
    private const int MILLISECONDS_PER_SECOND = 1_000;

    public static async Task<Mp4FinalizeResult> FinalizeAsync(
        string ffmpegPath, string fragmentedPath, string stagingPath, ILogSink log, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        long size;
        try
        {
            size = new FileInfo(fragmentedPath).Length;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Warn($"Mp4Finalizer - source unreadable. Source={Path.GetFileName(fragmentedPath)} Error={exception.Message}");
            return new Mp4FinalizeResult(Mp4FinalizeOutcome.Unreadable, null, 0, clock.Elapsed, exception.Message);
        }

        var timeout = TimeSpan.FromMilliseconds(BASE_TIMEOUT_MS + (size / BYTES_PER_EXTRA_SECOND * MILLISECONDS_PER_SECOND));

        var full = await TryRemuxAsync(ffmpegPath, fragmentedPath, stagingPath, "0", timeout, log, cancellationToken);
        if (full.Layout != null)
        {
            return new Mp4FinalizeResult(Mp4FinalizeOutcome.Progressive, stagingPath, full.Layout.DurationMs, clock.Elapsed, null);
        }

        var videoOnly = await TryRemuxAsync(ffmpegPath, fragmentedPath, stagingPath, "0:v", timeout, log, cancellationToken);
        if (videoOnly.Layout != null)
        {
            return new Mp4FinalizeResult(
                Mp4FinalizeOutcome.ProgressiveVideoOnly, stagingPath, videoOnly.Layout.DurationMs, clock.Elapsed, full.Detail);
        }

        TryDelete(stagingPath, log);

        var source = TryInspect(fragmentedPath, log);
        if (source is { HasFtyp: true, HasMoov: true, IsFragmented: true })
        {
            return new Mp4FinalizeResult(Mp4FinalizeOutcome.FragmentedAsIs, fragmentedPath, source.DurationMs, clock.Elapsed, videoOnly.Detail);
        }

        return new Mp4FinalizeResult(Mp4FinalizeOutcome.Unreadable, null, 0, clock.Elapsed, videoOnly.Detail);
    }

    /// <summary>One remux attempt; the layout is non-null only when the output is a real progressive movie.</summary>
    private static async Task<(Mp4Layout? Layout, string? Detail)> TryRemuxAsync(
        string ffmpegPath, string source, string staging, string map, TimeSpan timeout, ILogSink log, CancellationToken cancellationToken)
    {
        FfmpegRunResult run;
        try
        {
            run = await FfmpegProcess.RunAsync(
                ffmpegPath,
                FfmpegProcess.Quiet("-y", "-i", source, "-map", map, "-c", "copy", "-movflags", "+faststart", "-f", "mp4", staging),
                timeout,
                null,
                cancellationToken);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Warn($"Mp4Finalizer - ffmpeg could not start. Error={exception.Message}");
            return (null, exception.Message);
        }

        var detail = run.StderrTail.Trim();
        if (!run.Succeeded)
        {
            log.Warn(
                $"Mp4Finalizer - remux failed. Map={map} ExitCode={run.ExitCode} TimedOut={run.TimedOut} Cancelled={run.Cancelled} "
                + $"ElapsedMs={run.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)} Stderr={detail}");
            return (null, detail);
        }

        var layout = TryInspect(staging, log);
        if (layout is { HasMoov: true, MoovBeforeMdat: true, IsFragmented: false, DurationMs: > 0 })
        {
            log.Info(
                $"Mp4Finalizer - remuxed - Map={map} DurationMs={layout.DurationMs} "
                + $"ElapsedMs={run.Elapsed.TotalMilliseconds.ToString("F0", CultureInfo.InvariantCulture)}");
            return (layout, null);
        }

        log.Warn($"Mp4Finalizer - remux produced no playable movie. Map={map} Layout={layout} Stderr={detail}");
        return (null, detail.Length == 0 ? "The remuxed file had no playable movie." : detail);
    }

    private static Mp4Layout? TryInspect(string path, ILogSink log)
    {
        try
        {
            return File.Exists(path) ? Mp4BoxInspector.Inspect(path) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Warn($"Mp4Finalizer - could not inspect. File={Path.GetFileName(path)} Error={exception.Message}");
            return null;
        }
    }

    private static void TryDelete(string path, ILogSink log)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            log.Warn($"Mp4Finalizer - staging file left for the sweep. File={Path.GetFileName(path)} Error={exception.Message}");
        }
    }
}
