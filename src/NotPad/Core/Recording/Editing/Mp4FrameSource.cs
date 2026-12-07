namespace NotPad.Core.Recording.Editing;

/// <summary>Grabs single MP4 frames with ffmpeg, for stepping and scrubbing; too slow to play from.</summary>
/// <remarks>
/// Seeking before <c>-i</c> decodes from the previous keyframe, so each grab is frame-accurate but costs a process
/// start. Each grab is at the exact moment asked for, never rounded: the cutter keeps frames from a mark onward, so a
/// rounded grab could show a frame the saved video will not start with. The last few pictures are kept, so stepping
/// back and forth over the same moments does not start ffmpeg again.
/// </remarks>
internal sealed class Mp4FrameSource(string ffmpegPath, string sourcePath, long durationMs, int width, int height, ILogSink log)
    : IVideoFrameSource
{
    private const long STEP_MS = 100;
    private const int CACHE_ENTRIES = 24;
    private const int GRAB_TIMEOUT_MS = 10_000;
    private const string NO_LENGTH_MESSAGE = "This video's length could not be read.";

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

    /// <summary>Opens <paramref name="sourcePath"/>: its length from the file's boxes, its size from ffmpeg's listing.</summary>
    /// <exception cref="RecordingEditException">The file has no readable length.</exception>
    public static async Task<Mp4FrameSource> OpenAsync(string ffmpegPath, string sourcePath, ILogSink log, CancellationToken cancellationToken)
    {
        // Reading the boxes walks the file, which for a long recording on a slow disk is not instant.
        var layout = await Task.Run(() => Mp4BoxInspector.Inspect(sourcePath), cancellationToken).ConfigureAwait(false);
        if (layout.DurationMs <= 0)
        {
            throw new RecordingEditException(NO_LENGTH_MESSAGE);
        }

        var probe = await Mp4Probe.ProbeAsync(ffmpegPath, sourcePath, log, cancellationToken).ConfigureAwait(false);
        return new Mp4FrameSource(ffmpegPath, sourcePath, layout.DurationMs, probe.Width ?? 0, probe.Height ?? 0, log);
    }

    public long StepMs(long fromMs, int direction) => Math.Clamp(fromMs + (Math.Sign(direction) * STEP_MS), 0, durationMs);

    // The very end has no frame to decode; the moment just before it is what is on screen there.
    public long FrameKeyAt(long positionMs) => Math.Clamp(positionMs, 0, Math.Max(0, durationMs - 1));

    public async Task<byte[]> GetFrameAsync(long positionMs, CancellationToken cancellationToken)
    {
        var key = FrameKeyAt(positionMs);
        lock (_cacheLock)
        {
            if (_cache.TryGetValue(key, out var hit))
            {
                _recent.Remove(hit);
                _recent.AddFirst(hit);
                return hit.Value.Image;
            }
        }

        var image = await GrabAsync(key, cancellationToken).ConfigureAwait(false);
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

    public void Dispose()
    {
        lock (_cacheLock)
        {
            _cache.Clear();
            _recent.Clear();
        }
    }

    private async Task<byte[]> GrabAsync(long positionMs, CancellationToken cancellationToken)
    {
        var seconds = FfmpegProcess.Seconds(positionMs);
        using MemoryStream output = new();

        FfmpegRunResult run;
        try
        {
            run = await FfmpegProcess.RunAsync(
                ffmpegPath,
                FfmpegProcess.Quiet("-ss", seconds, "-i", sourcePath, "-frames:v", "1", "-f", "image2pipe", "-c:v", "mjpeg", "-q:v", "3", "pipe:1"),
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
