using System.Globalization;
using System.Text.RegularExpressions;

namespace NotPad.Core.Recording.Editing;

/// <summary>What an MP4 holds, as far as cutting and previewing it care.</summary>
internal readonly record struct Mp4StreamInfo(bool HasAudio, int? Width, int? Height);

/// <summary>Reads an MP4's stream listing from ffmpeg itself, so no ffprobe is needed.</summary>
/// <remarks>
/// <c>ffmpeg -i file</c> with no output prints the streams on stderr and exits non-zero; the exit code is ignored and
/// only the listing is read. A failed probe answers "no audio, size unknown", which only costs the cut its audio
/// track rather than the whole cut.
/// </remarks>
internal static partial class Mp4Probe
{
    private const int PROBE_TIMEOUT_MS = 15_000;

    /// <summary>A stream listing is short, but metadata tags can push the stream lines far down.</summary>
    private const int LISTING_STDERR_CHARS = 16_000;

    public static async Task<Mp4StreamInfo> ProbeAsync(string ffmpegPath, string sourcePath, ILogSink log, CancellationToken cancellationToken)
    {
        FfmpegRunResult run;
        try
        {
            run = await FfmpegProcess.RunAsync(
                ffmpegPath,
                // Not FfmpegProcess.Quiet: "-loglevel error" would hide the stream listing this reads from stderr.
                ["-hide_banner", "-nostdin", "-i", sourcePath],
                TimeSpan.FromMilliseconds(PROBE_TIMEOUT_MS),
                null,
                LISTING_STDERR_CHARS,
                cancellationToken);
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            log.Warn($"Mp4Probe - ffmpeg could not start. Reason={exception.Message}");
            return new Mp4StreamInfo(false, null, null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var size = ParseVideoSize(run.StderrTail);
        if (run.TimedOut || size == null)
        {
            // Answering "no audio" here drops the cut's sound track, so say why in the log rather than guessing quietly.
            log.Warn($"Mp4Probe - stream listing not read; treating the file as silent. TimedOut={run.TimedOut} ExitCode={run.ExitCode} File={Path.GetFileName(sourcePath)}");
        }

        return new Mp4StreamInfo(HasAudioStream(run.StderrTail), size?.Width, size?.Height);
    }

    /// <summary>True when the listing has an audio stream.</summary>
    internal static bool HasAudioStream(string listing) => AudioStream().IsMatch(listing);

    /// <summary>The first video stream's size from the listing, or null.</summary>
    internal static (int Width, int Height)? ParseVideoSize(string listing)
    {
        var match = VideoSize().Match(listing);
        return match.Success
            && int.TryParse(match.Groups["width"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var width)
            && int.TryParse(match.Groups["height"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var height)
            && width > 0 && height > 0
            ? (width, height)
            : null;
    }

    [GeneratedRegex(@"Stream #\d+:\d+.*?: Audio:", RegexOptions.CultureInvariant)]
    private static partial Regex AudioStream();

    // The size is the first "WxH" after "Video:" on the stream line. A codec tag such as 0x31637661 has a single digit
    // before its x, which the two-digit minimum rules out.
    [GeneratedRegex(@"Stream #\d+:\d+.*?: Video:[^\r\n]*?\b(?<width>\d{2,5})x(?<height>\d{2,5})\b", RegexOptions.CultureInvariant)]
    private static partial Regex VideoSize();
}
