using System.Globalization;

namespace NotPad.Core.Recording;

/// <summary>Makes a video start at a moment, for a "jump to 01:42" link on an MP4 recording.</summary>
/// <remarks>
/// <para>
/// An external player cannot be driven to a timestamp, so a clip starting at the moment is made and
/// opened instead. It is a stream copy from the keyframe at or before the moment (at most two seconds
/// early with the recorder's GOP), fast at any length.
/// </para>
/// <para>
/// Clip names encode the source's name, size, modification time and offset, so a repeat click reuses
/// the clip and a rewritten source never gets a stale one. Only clips older than
/// <see cref="CLIP_MAX_AGE_MINUTES"/> are swept, so one a player has open is left alone.
/// </para>
/// </remarks>
internal static class VideoJump
{
    internal const string CLIP_PREFIX = "jump-";
    private const string CLIP_EXTENSION = ".mp4";
    private const string PARTIAL_SUFFIX = ".part";
    private const int PROCESS_TIMEOUT_MS = 20_000;

    /// <summary>Long enough that a clip a player still has open is not pulled from under it.</summary>
    private const int CLIP_MAX_AGE_MINUTES = 60;

    /// <summary>
    /// Builds (or reuses) a clip of <paramref name="sourcePath"/> starting at <paramref name="positionMs"/>.
    /// A position of zero needs no clip and returns the source itself.
    /// </summary>
    public static async Task<VideoJumpResult> BuildAsync(
        string? ffmpegPath, string sourcePath, long positionMs, string tempDirectory, ILogSink log, CancellationToken cancellationToken)
    {
        if (positionMs <= 0)
        {
            return new VideoJumpResult(sourcePath, VideoJumpFailure.None, null);
        }

        if (ffmpegPath == null)
        {
            return VideoJumpResult.Failed(VideoJumpFailure.NoFfmpeg, null);
        }

        string clipPath;
        try
        {
            FileInfo source = new(sourcePath);
            var stem = Path.GetFileNameWithoutExtension(sourcePath);
            clipPath = Path.Combine(
                tempDirectory,
                string.Create(CultureInfo.InvariantCulture, $"{CLIP_PREFIX}{stem}-{source.Length}-{source.LastWriteTimeUtc.Ticks}-{positionMs}{CLIP_EXTENSION}"));

            if (File.Exists(clipPath) && new FileInfo(clipPath).Length > 0)
            {
                return new VideoJumpResult(clipPath, VideoJumpFailure.None, null);
            }

            Directory.CreateDirectory(tempDirectory);
            await Task.Run(() => SweepOldClips(tempDirectory, clipPath, log), cancellationToken);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"VideoJump - clip could not be prepared. Reason={exception.Message}");
            return VideoJumpResult.Failed(VideoJumpFailure.FileError, exception.Message);
        }

        var seconds = (positionMs / 1000.0).ToString("0.###", CultureInfo.InvariantCulture);
        var partialPath = clipPath + PARTIAL_SUFFIX;
        FfmpegRunResult run;
        try
        {
            run = await FfmpegProcess.RunAsync(
                ffmpegPath,
                FfmpegProcess.Quiet(
                    "-y", "-ss", seconds, "-i", sourcePath, "-map", "0", "-c", "copy",
                    "-avoid_negative_ts", "make_zero", "-movflags", "+faststart", "-f", "mp4", partialPath),
                TimeSpan.FromMilliseconds(PROCESS_TIMEOUT_MS),
                null,
                cancellationToken);
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            log.Warn($"VideoJump - ffmpeg could not start. Reason={exception.Message}");
            return VideoJumpResult.Failed(VideoJumpFailure.FfmpegFailed, exception.Message);
        }

        try
        {
            if (run.Succeeded && File.Exists(partialPath) && new FileInfo(partialPath).Length > 0)
            {
                File.Move(partialPath, clipPath, overwrite: true);
                log.Info($"VideoJump - clip ready - Source={Path.GetFileName(sourcePath)} PositionMs={positionMs} ElapsedMs={(long)run.Elapsed.TotalMilliseconds}");
                return new VideoJumpResult(clipPath, VideoJumpFailure.None, null);
            }

            File.Delete(partialPath);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"VideoJump - clip could not be finished. Reason={exception.Message}");
            return VideoJumpResult.Failed(VideoJumpFailure.FileError, exception.Message);
        }

        if (run.TimedOut)
        {
            log.Warn($"VideoJump - ffmpeg did not finish in time. Source={Path.GetFileName(sourcePath)}");
            return VideoJumpResult.Failed(VideoJumpFailure.TimedOut, null);
        }

        log.Warn($"VideoJump - ffmpeg could not make the clip. ExitCode={run.ExitCode} Cancelled={run.Cancelled} Error={run.StderrTail.Trim()}");
        return VideoJumpResult.Failed(VideoJumpFailure.FfmpegFailed, run.StderrTail.Trim());
    }

    private static void SweepOldClips(string tempDirectory, string keep, ILogSink log)
    {
        var staleBefore = DateTime.UtcNow.AddMinutes(-CLIP_MAX_AGE_MINUTES);
        foreach (var path in Directory.EnumerateFiles(tempDirectory, CLIP_PREFIX + "*"))
        {
            if (string.Equals(path, keep, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                if (File.GetLastWriteTimeUtc(path) < staleBefore)
                {
                    File.Delete(path);
                }
            }
            catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
            {
                // In use by a player, most likely. It is swept next time.
                log.Info($"VideoJump - old clip left for the next sweep. File={Path.GetFileName(path)} Reason={exception.Message}");
            }
        }
    }
}
