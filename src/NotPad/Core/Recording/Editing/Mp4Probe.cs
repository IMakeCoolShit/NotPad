using System.Globalization;
using System.Text.RegularExpressions;

namespace NotPad.Core.Recording.Editing;

/// <summary>What an MP4 holds, as far as cutting and previewing it care.</summary>
/// <param name="FramesPerSecond">The video's frame rate as its listing gives it ("30 fps"), or null when unknown.</param>
/// <param name="DurationMs">How long the listing says the file plays, or null when it does not say.</param>
internal readonly record struct Mp4StreamInfo(bool HasAudio, int? Width, int? Height, double? FramesPerSecond = null, long? DurationMs = null);

/// <summary>What a file offered as music holds: whether it has sound, and how long it plays (null when unknown).</summary>
internal readonly record struct SoundFileInfo(bool HasAudio, long? DurationMs);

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
        if (await ListAsync(ffmpegPath, sourcePath, log, cancellationToken) is not { } run)
        {
            return new Mp4StreamInfo(false, null, null);
        }

        var size = ParseVideoSize(run.StderrTail);
        if (run.TimedOut || size == null)
        {
            // Answering "no audio" here drops the cut's sound track, so say why in the log rather than guessing quietly.
            log.Warn($"Mp4Probe - stream listing not read; treating the file as silent. TimedOut={run.TimedOut} ExitCode={run.ExitCode} File={Path.GetFileName(sourcePath)}");
        }

        return new Mp4StreamInfo(HasAudioStream(run.StderrTail), size?.Width, size?.Height, ParseFramesPerSecond(run.StderrTail), ParseDuration(run.StderrTail));
    }

    /// <summary>Whether a file (audio or video, any format ffmpeg reads) has sound, and how long it plays.</summary>
    public static async Task<SoundFileInfo> ProbeSoundAsync(string ffmpegPath, string path, ILogSink log, CancellationToken cancellationToken) =>
        await ListAsync(ffmpegPath, path, log, cancellationToken) is { } run
            ? new SoundFileInfo(HasAudioStream(run.StderrTail), ParseDuration(run.StderrTail))
            : new SoundFileInfo(false, null);

    /// <summary>The "Duration: 00:01:02.34" of the listing in milliseconds, or null when it has none.</summary>
    internal static long? ParseDuration(string listing)
    {
        var match = Duration().Match(listing);
        if (!match.Success)
        {
            return null;
        }

        var hours = int.Parse(match.Groups["h"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        var minutes = int.Parse(match.Groups["m"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);
        var seconds = double.Parse(match.Groups["s"].ValueSpan, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
        return (long)Math.Round(((((hours * 60L) + minutes) * 60) + seconds) * 1_000);
    }

    /// <summary>ffmpeg's listing of <paramref name="path"/> (its exit code ignored), or null when ffmpeg could not start.</summary>
    private static async Task<FfmpegRunResult?> ListAsync(string ffmpegPath, string path, ILogSink log, CancellationToken cancellationToken)
    {
        FfmpegRunResult run;
        try
        {
            run = await FfmpegProcess.RunAsync(
                ffmpegPath,
                // Not FfmpegProcess.Quiet: "-loglevel error" would hide the stream listing this reads from stderr.
                ["-hide_banner", "-nostdin", "-i", path],
                TimeSpan.FromMilliseconds(PROBE_TIMEOUT_MS),
                null,
                LISTING_STDERR_CHARS,
                cancellationToken);
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            log.Warn($"Mp4Probe - ffmpeg could not start. Reason={exception.Message}");
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return run;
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

    /// <summary>The first video stream's frame rate from the listing ("29.97 fps"), or null.</summary>
    internal static double? ParseFramesPerSecond(string listing)
    {
        var match = VideoFps().Match(listing);
        return match.Success
            && double.TryParse(match.Groups["fps"].ValueSpan, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var fps)
            && fps > 0
            ? fps
            : null;
    }

    [GeneratedRegex(@"Stream #\d+:\d+.*?: Video:[^\r\n]*?, (?<fps>\d+(?:\.\d+)?) fps\b", RegexOptions.CultureInvariant)]
    private static partial Regex VideoFps();

    [GeneratedRegex(@"Duration: (?<h>\d+):(?<m>\d{2}):(?<s>\d{2}(?:\.\d+)?)", RegexOptions.CultureInvariant)]
    private static partial Regex Duration();

    [GeneratedRegex(@"Stream #\d+:\d+.*?: Audio:", RegexOptions.CultureInvariant)]
    private static partial Regex AudioStream();

    // The size is the first "WxH" after "Video:" on the stream line. A codec tag such as 0x31637661 has a single digit
    // before its x, which the two-digit minimum rules out.
    [GeneratedRegex(@"Stream #\d+:\d+.*?: Video:[^\r\n]*?\b(?<width>\d{2,5})x(?<height>\d{2,5})\b", RegexOptions.CultureInvariant)]
    private static partial Regex VideoSize();
}
