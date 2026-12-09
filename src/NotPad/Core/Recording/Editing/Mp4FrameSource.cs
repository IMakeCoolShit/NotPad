using System.Globalization;
using System.Runtime.CompilerServices;
using NotPad.Core.Recording.Editing.Playback;

namespace NotPad.Core.Recording.Editing;

/// <summary>Grabs single MP4 frames with ffmpeg, for stepping and scrubbing; too slow to play from.</summary>
/// <remarks>
/// Seeking before <c>-i</c> decodes from the previous keyframe, so each grab is frame-accurate but costs a process
/// start. Each grab is at the exact moment asked for, never rounded: the cutter keeps frames from a mark onward, so a
/// rounded grab could show a frame the saved video will not start with. The last few pictures are kept, so stepping
/// back and forth over the same moments does not start ffmpeg again.
/// <para>
/// The filmstrip's pictures come from one ffmpeg per run of evenly spaced moments (<see cref="GetThumbnailsAsync"/>):
/// starting a process costs more than decoding the frames between two thumbnails close together, and far apart only
/// the keyframes are decoded. Very far apart, a seek per picture reads least, so those are grabbed one at a time.
/// </para>
/// </remarks>
internal sealed class Mp4FrameSource(string ffmpegPath, string sourcePath, long durationMs, int width, int height, ILogSink log, int savedFps = Mp4Cutter.ZOOM_FPS)
    : IVideoFrameSource
{
    private const double MICROSECONDS_PER_MILLISECOND = 1_000;
    private const double MICROSECONDS_PER_SECOND = 1_000_000;
    private const string MICROSECONDS_FORMAT = "0.######";

    private const long STEP_MS = 100;
    private const int CACHE_ENTRIES = 24;
    private const int GRAB_TIMEOUT_MS = 10_000;
    private const int MIN_THUMBNAIL_HEIGHT = 16;
    private const string FULL_QUALITY = "3";
    private const string THUMBNAIL_QUALITY = "5";
    private const string NO_LENGTH_MESSAGE = "This video's length could not be read.";

    /// <summary>From this far apart, a run of thumbnails decodes only keyframes: near enough, at a fraction of the work.</summary>
    internal const long KEYFRAME_STEP_MS = 2_000;

    /// <summary>Beyond this far apart, decoding even the keyframes between thumbnails costs more than seeking to each.</summary>
    internal const long MAX_RUN_STEP_MS = 30_000;

    /// <summary>A run is background work: two decoder threads leave the rest of the machine to playback and the preview.</summary>
    private const string RUN_DECODER_THREADS = "2";

    private readonly Dictionary<long, LinkedListNode<(long Key, byte[] Image)>> _cache = [];
    private readonly LinkedList<(long Key, byte[] Image)> _recent = new();
    private readonly Lock _cacheLock = new();

    public long DurationMs => durationMs;

    public int Width => width;

    public int Height => height;

    public bool CanPlay => false;

    /// <summary>The ffmpeg this grabs with, which playback and the sound lane stream from too.</summary>
    public string FfmpegPath => ffmpegPath;

    public string SourcePath => sourcePath;

    /// <summary>
    /// Opens <paramref name="sourcePath"/>: its length from the file's boxes, or from ffmpeg's listing when the boxes do not
    /// say (a fragmented MP4 as phones and stock sites save it, its length only in the fragments); its size from the listing.
    /// </summary>
    /// <exception cref="RecordingEditException">The file has no readable length.</exception>
    public static async Task<Mp4FrameSource> OpenAsync(string ffmpegPath, string sourcePath, ILogSink log, CancellationToken cancellationToken)
    {
        // Reading the boxes walks the file, which for a long recording on a slow disk is not instant.
        var layout = await Task.Run(() => Mp4BoxInspector.Inspect(sourcePath), cancellationToken).ConfigureAwait(false);
        var probe = await Mp4Probe.ProbeAsync(ffmpegPath, sourcePath, log, cancellationToken).ConfigureAwait(false);
        var durationMs = layout.DurationMs > 0 ? layout.DurationMs : probe.DurationMs ?? 0;
        if (durationMs <= 0)
        {
            throw new RecordingEditException(NO_LENGTH_MESSAGE);
        }

        if (layout.DurationMs <= 0)
        {
            log.Info($"Mp4FrameSource - length taken from ffmpeg's listing; the file's boxes give none. DurationMs={durationMs} File={Path.GetFileName(sourcePath)}");
        }

        return new Mp4FrameSource(ffmpegPath, sourcePath, durationMs, probe.Width ?? 0, probe.Height ?? 0, log, SavedFrames.FpsFor(probe.FramesPerSecond));
    }

    public int? SavedFps => savedFps;

    public long StepMs(long fromMs, int direction) => Math.Clamp(fromMs + (Math.Sign(direction) * STEP_MS), 0, durationMs);

    // The very end has no frame to decode; the moment just before it is what is on screen there.
    public long FrameKeyAt(long positionMs) => Math.Clamp(positionMs, 0, Math.Max(0, durationMs - 1));

    public Task<byte[]> GetFrameAsync(long positionMs, CancellationToken cancellationToken) => GetFrameAtAsync(positionMs, cancellationToken);

    /// <summary>The picture at a moment to the microsecond: a saved frame's moment is rarely a whole millisecond.</summary>
    public async Task<byte[]> GetFrameAtAsync(double positionMs, CancellationToken cancellationToken)
    {
        // Half a microsecond is taken off before rounding up, so a moment a hair past a frame's start still shows it.
        var clamped = Math.Clamp(positionMs, 0, Math.Max(0, durationMs - 1));
        var key = (long)Math.Ceiling((clamped * MICROSECONDS_PER_MILLISECOND) - 0.5);
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var hit))
            {
                _recent.Remove(hit);
                _recent.AddFirst(hit);
                return hit.Value.Image;
            }
        }

        var seconds = (key / MICROSECONDS_PER_SECOND).ToString(MICROSECONDS_FORMAT, CultureInfo.InvariantCulture);
        var image = await RunGrabAsync((long)(key / MICROSECONDS_PER_MILLISECOND), GrabArguments(sourcePath, seconds, maxHeight: null), cancellationToken)
            .ConfigureAwait(false);
        lock (_cacheLock)
        {
            if (!_cache.ContainsKey(key))
            {
                _cache[key] = _recent.AddFirst((key, image));
                if (_recent.Count > CACHE_ENTRIES)
                {
                    _cache.Remove(_recent.Last!.Value.Key);
                    _recent.RemoveLast();
                }
            }
        }

        return image;
    }

    /// <summary>
    /// A small grab for the filmstrip: scaled down by ffmpeg, so a thumbnail costs a fraction of a full frame, and not
    /// cached here, so the filmstrip does not push the frames being stepped through out of the preview's cache.
    /// </summary>
    public Task<byte[]> GetThumbnailAsync(long positionMs, int maxHeight, CancellationToken cancellationToken) =>
        GrabAsync(FrameKeyAt(positionMs), Math.Max(MIN_THUMBNAIL_HEIGHT, maxHeight), cancellationToken);

    /// <summary>
    /// A run of thumbnails from one ffmpeg, which writes them as it decodes: each is handed over as it arrives. Ends early,
    /// without an error, when ffmpeg stops short (the end of the file, a damaged stretch); the rest are grabbed singly.
    /// </summary>
    public async IAsyncEnumerable<byte[]> GetThumbnailsAsync(
        long firstMs, long stepMs, int count, int maxHeight, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (count <= 0)
        {
            yield break;
        }

        if (count == 1 || stepMs <= 0 || stepMs > MAX_RUN_STEP_MS)
        {
            for (var index = 0; index < count; index++)
            {
                yield return await GetThumbnailAsync(firstMs + (index * stepMs), maxHeight, cancellationToken).ConfigureAwait(false);
            }

            yield break;
        }

        var arguments = RunArguments(sourcePath, FrameKeyAt(firstMs), stepMs, count, Math.Max(MIN_THUMBNAIL_HEIGHT, maxHeight));
        FfmpegPipe pipe;
        try
        {
            pipe = FfmpegPipe.Start(ffmpegPath, arguments, inBackground: true);
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            log.Warn($"Mp4FrameSource - ffmpeg could not start. Reason={exception.Message}");
            throw new RecordingEditException("ffmpeg could not be started to show this video.", exception);
        }

        // Cancelling kills ffmpeg at once, which also ends the read waiting on it.
        using (pipe)
        using (cancellationToken.Register(pipe.Dispose))
        {
            JpegStreamReader reader = new(pipe.Output);
            var produced = 0;
            while (produced < count && await ReadThumbnailAsync(reader, pipe, cancellationToken).ConfigureAwait(false) is { } image)
            {
                produced++;
                yield return image;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (produced < count)
            {
                log.Info($"Mp4FrameSource - Thumbnail run ended early. FirstMs={firstMs} StepMs={stepMs} Count={count} Produced={produced} Reason={pipe.StderrTail.Trim()}");
            }
        }
    }

    /// <summary>
    /// The ffmpeg arguments for a run of <paramref name="count"/> thumbnails from <paramref name="firstMs"/>, one every
    /// <paramref name="stepMs"/>: the <c>fps</c> filter picks the picture on screen at each, padding from the start so
    /// the n-th image out is always the n-th moment.
    /// </summary>
    internal static IReadOnlyList<string> RunArguments(string sourcePath, long firstMs, long stepMs, int count, int maxHeight)
    {
        List<string> arguments = ["-threads", RUN_DECODER_THREADS];
        if (stepMs >= KEYFRAME_STEP_MS)
        {
            // From the keyframe before the first moment, so each moment shows the last keyframe at or before it.
            arguments.AddRange(["-skip_frame", "nokey", "-noaccurate_seek"]);
        }

        // Rounding up gives each moment the last frame at or before it: the picture on screen then, as a single grab shows.
        arguments.AddRange(
        [
            "-ss", FfmpegProcess.Seconds(firstMs),
            "-t", FfmpegProcess.Seconds(stepMs * count),
            "-i", sourcePath,
            "-an", "-sn",
            "-vf", string.Create(CultureInfo.InvariantCulture, $"fps=fps=1000/{stepMs}:start_time=0:round=up,scale=-2:'min({maxHeight},ih)'"),
            "-frames:v", count.ToString(CultureInfo.InvariantCulture),
            "-f", "image2pipe", "-c:v", "mjpeg", "-q:v", THUMBNAIL_QUALITY, "pipe:1"
        ]);
        return FfmpegProcess.Quiet([.. arguments]);
    }

    /// <summary>The run's next picture, or null when ffmpeg has stopped writing them (or was stopped).</summary>
    private async Task<byte[]?> ReadThumbnailAsync(JpegStreamReader reader, FfmpegPipe pipe, CancellationToken cancellationToken)
    {
        try
        {
            return await reader.ReadNextAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Killed by a cancel (the caller then sees it as one), or the pipe broke.
            if (!cancellationToken.IsCancellationRequested)
            {
                log.Warn($"Mp4FrameSource - Thumbnail run could not be read. Reason={exception.Message} Stderr={pipe.StderrTail.Trim()}");
            }

            return null;
        }
        catch (InvalidDataException exception)
        {
            log.Warn($"Mp4FrameSource - Thumbnail run was not a run of pictures. Reason={exception.Message}");
            return null;
        }
    }

    /// <summary>The picture at <paramref name="positionMs"/>, whole and lossless: a PNG, for keeping. Never cached.</summary>
    public Task<byte[]> GetStillAsync(long positionMs, CancellationToken cancellationToken) =>
        RunGrabAsync(FrameKeyAt(positionMs), StillArguments(sourcePath, FrameKeyAt(positionMs)), cancellationToken);

    /// <summary>The ffmpeg arguments for a still: one whole frame at the exact moment, written as a PNG.</summary>
    internal static IReadOnlyList<string> StillArguments(string sourcePath, long positionMs) =>
        FfmpegProcess.Quiet(
            "-ss", FfmpegProcess.Seconds(positionMs), "-i", sourcePath, "-frames:v", "1", "-an", "-sn",
            "-f", "image2pipe", "-c:v", "png", "pipe:1");

    /// <summary>The ffmpeg arguments for one grab: the whole frame, or one scaled down to <paramref name="maxHeight"/> pixels tall.</summary>
    internal static IReadOnlyList<string> GrabArguments(string sourcePath, long positionMs, int? maxHeight) =>
        GrabArguments(sourcePath, FfmpegProcess.Seconds(positionMs), maxHeight);

    private static IReadOnlyList<string> GrabArguments(string sourcePath, string seconds, int? maxHeight)
    {
        List<string> arguments = ["-ss", seconds, "-i", sourcePath, "-frames:v", "1"];
        if (maxHeight is { } height)
        {
            // Never scaled up; -2 keeps the width even, as mjpeg's 4:2:0 wants.
            arguments.AddRange(["-vf", string.Create(CultureInfo.InvariantCulture, $"scale=-2:'min({height},ih)'")]);
        }

        arguments.AddRange(["-f", "image2pipe", "-c:v", "mjpeg", "-q:v", maxHeight == null ? FULL_QUALITY : THUMBNAIL_QUALITY, "pipe:1"]);
        return FfmpegProcess.Quiet([.. arguments]);
    }

    public void Dispose()
    {
        lock (_cacheLock)
        {
            _cache.Clear();
            _recent.Clear();
        }
    }

    private Task<byte[]> GrabAsync(long positionMs, int? maxHeight, CancellationToken cancellationToken) =>
        RunGrabAsync(positionMs, GrabArguments(sourcePath, positionMs, maxHeight), cancellationToken);

    private async Task<byte[]> RunGrabAsync(long positionMs, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var seconds = FfmpegProcess.Seconds(positionMs);
        using MemoryStream output = new();

        FfmpegRunResult run;
        try
        {
            run = await FfmpegProcess.RunAsync(
                ffmpegPath,
                arguments,
                TimeSpan.FromMilliseconds(GRAB_TIMEOUT_MS),
                output,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            log.Warn($"Mp4FrameSource - ffmpeg could not start. Reason={exception.Message}");
            throw new RecordingEditException("ffmpeg could not be started to show this video.", exception);
        }

        if (run.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (!run.Succeeded || output.Length == 0)
        {
            log.Warn($"Mp4FrameSource - grab failed. PositionMs={positionMs} ExitCode={run.ExitCode} TimedOut={run.TimedOut}");
            throw new RecordingEditException($"No picture at {seconds} s.");
        }

        return output.ToArray();
    }
}
