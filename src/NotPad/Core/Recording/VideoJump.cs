using System.Globalization;

namespace NotPad.Core.Recording;

/// <summary>Makes a video start at a moment, for a "jump to 01:42" link on an MP4 recording.</summary>
/// <remarks>
/// <para>
/// An MP4 opens in the user's own video player, which no application can drive to a timestamp
/// from the outside. So a clip is made that begins at the moment, and opening it lands the player
/// there.
/// </para>
/// <para>
/// <b>Stream copy, not re-encode.</b> The clip starts at the keyframe at or before the moment,
/// which with the recorder's two-second GOP is at most two seconds early (up to about six on
/// recordings made before that change), and it is made in well under a second at any length.
/// The frame-accurate re-encode it replaces ran at about 3.5x real time on 4K and hit its 20 s
/// timeout on anything over a minute or so, at which point the jump silently opened at the start.
/// Phase 2's in-app player seeks natively and makes the jump exact.
/// </para>
/// <para>
/// Clips live in the temp folder under a name built from the source's name, size, modification
/// time and the offset, so a second click reuses the clip and a re-written source never gets a
/// stale one. A clip is reused before anything is swept, and only clips older than
/// <see cref="CLIP_MAX_AGE_MINUTES"/> are swept, so the one a player has open is left alone.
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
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
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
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
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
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
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // In use by a player, most likely. It is swept next time.
                log.Info($"VideoJump - old clip left for the next sweep. File={Path.GetFileName(path)} Reason={exception.Message}");
            }
        }
    }
}
