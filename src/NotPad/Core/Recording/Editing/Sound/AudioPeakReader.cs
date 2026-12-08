using System.Collections.Concurrent;
using System.Globalization;

namespace NotPad.Core.Recording.Editing.Sound;

/// <summary>
/// Reads a recording's sound as <see cref="AudioPeaks"/> for the editor's sound lane: ffmpeg decodes the first audio
/// stream to low-rate mono float PCM on stdout, folded into peaks as it streams, so nothing the size of the sound is
/// ever buffered.
/// </summary>
/// <remarks>
/// A file with no audio stream makes <c>-map 0:a:0</c> fail with "matches no streams", which is read as
/// <see cref="AudioPeaksOutcome.NoAudio"/> rather than as a failure. Results are kept per file (path, size and write
/// time), so reopening the editor on the same recording does not decode it again.
/// </remarks>
internal static class AudioPeakReader
{
    /// <summary>Enough columns for a wide window showing the whole recording; each one is a few bytes.</summary>
    internal const int MIN_BUCKET_COUNT = 2_000;

    /// <summary>A cap for very long recordings: a few megabytes of peaks at most.</summary>
    internal const int MAX_BUCKET_COUNT = 1_000_000;

    /// <summary>One bucket per this many milliseconds, so the lane zoomed in to a second still has a shape, not blocks.</summary>
    internal const long BUCKET_MS = 5;

    /// <summary>Low, since only the outline is drawn: 8 kHz still gives several samples per bucket on a short clip.</summary>
    internal const int SAMPLE_RATE = 8_000;

    internal const string NO_AUDIO_MARKER = "matches no streams";

    private const int CACHE_ENTRIES = 16;

    /// <summary>
    /// The most buckets kept across every cached recording: about 32 MB of peaks, so a few very long recordings opened
    /// one after another cannot pile up hundreds of megabytes.
    /// </summary>
    internal const long MAX_CACHED_BUCKETS = 4_000_000;
    private const int BASE_TIMEOUT_MS = 60_000;

    /// <summary>Decoding runs far faster than real time; a twentieth of the length on top of the base is plenty.</summary>
    private const int TIMEOUT_DIVISOR = 20;
    private const int STDERR_TAIL_CHARS = 4_000;
    private const double MILLISECONDS_PER_SECOND = 1_000;

    private static readonly ConcurrentDictionary<CacheKey, AudioPeaksResult> _cache = new();

    /// <summary>The sound of <paramref name="sourcePath"/>, <paramref name="durationMs"/> long.</summary>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public static async Task<AudioPeaksResult> ReadAsync(
        string ffmpegPath, string sourcePath, long durationMs, ILogSink log, CancellationToken cancellationToken)
    {
        var key = CacheKey.For(sourcePath);
        if (key is { } known && _cache.TryGetValue(known, out var cached))
        {
            return cached;
        }

        var result = await DecodeAsync(ffmpegPath, sourcePath, durationMs, log, cancellationToken).ConfigureAwait(false);
        if (key is { } fresh && result.Outcome != AudioPeaksOutcome.Failed)
        {
            if (_cache.Count >= CACHE_ENTRIES || CachedBuckets() + (result.Peaks?.BucketCount ?? 0) > MAX_CACHED_BUCKETS)
            {
                _cache.Clear();
            }

            _cache[fresh] = result;
        }

        return result;
    }

    /// <summary>How many buckets the cache holds now, across every recording in it.</summary>
    internal static long CachedBuckets() => _cache.Values.Sum(cached => (long)(cached.Peaks?.BucketCount ?? 0));

    /// <summary>How many buckets a recording <paramref name="durationMs"/> long is read into.</summary>
    internal static int BucketCountFor(long durationMs) => (int)Math.Clamp(durationMs / BUCKET_MS, MIN_BUCKET_COUNT, MAX_BUCKET_COUNT);

    /// <summary>True when ffmpeg's error output says the file has no audio stream to map.</summary>
    internal static bool SaysNoAudio(string stderr) => stderr.Contains(NO_AUDIO_MARKER, StringComparison.OrdinalIgnoreCase);

    internal static IReadOnlyList<string> BuildArguments(string sourcePath) =>
        FfmpegProcess.Quiet(
            "-i", sourcePath,
            "-map", "0:a:0",
            "-vn", "-sn", "-dn",
            "-ac", "1",
            "-ar", SAMPLE_RATE.ToString(CultureInfo.InvariantCulture),
            "-f", "f32le",
            "pipe:1");

    private static async Task<AudioPeaksResult> DecodeAsync(
        string ffmpegPath, string sourcePath, long durationMs, ILogSink log, CancellationToken cancellationToken)
    {
        var expectedSamples = (long)(Math.Max(1, durationMs) / MILLISECONDS_PER_SECOND * SAMPLE_RATE);
        PeakAccumulator peaks = new(BucketCountFor(durationMs), expectedSamples);
        await using PeakSinkStream sink = new(peaks);

        FfmpegRunResult run;
        try
        {
            run = await FfmpegProcess.RunAsync(
                ffmpegPath,
                BuildArguments(sourcePath),
                TimeSpan.FromMilliseconds(BASE_TIMEOUT_MS + (Math.Max(0, durationMs) / TIMEOUT_DIVISOR)),
                sink,
                STDERR_TAIL_CHARS,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            log.Warn($"AudioPeakReader - ffmpeg could not start. Reason={exception.Message}");
            return AudioPeaksResult.Failed;
        }

        if (run.Cancelled)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (!run.Succeeded)
        {
            if (!run.TimedOut && SaysNoAudio(run.StderrTail))
            {
                log.Info($"AudioPeakReader - No audio stream. File={Path.GetFileName(sourcePath)}");
                return AudioPeaksResult.NoAudio;
            }

            log.Warn($"AudioPeakReader - Sound not read. ExitCode={run.ExitCode} TimedOut={run.TimedOut} File={Path.GetFileName(sourcePath)}");
            return AudioPeaksResult.Failed;
        }

        if (peaks.SamplesSeen == 0)
        {
            log.Info($"AudioPeakReader - Audio stream is empty. File={Path.GetFileName(sourcePath)}");
            return AudioPeaksResult.NoAudio;
        }

        log.Info($"AudioPeakReader - Sound read. Samples={peaks.SamplesSeen} ElapsedMs={(long)run.Elapsed.TotalMilliseconds} File={Path.GetFileName(sourcePath)}");
        return new AudioPeaksResult(AudioPeaksOutcome.Read, peaks.ToPeaks(durationMs));
    }

    /// <summary>A file as it is now: the same path rewritten is a different entry.</summary>
    private readonly record struct CacheKey(string Path, long Length, DateTime WrittenUtc)
    {
        public static CacheKey? For(string path)
        {
            try
            {
                FileInfo file = new(path);
                return file.Exists ? new CacheKey(file.FullName, file.Length, file.LastWriteTimeUtc) : null;
            }
            catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
            {
                // Unreadable details only cost the cache; the decode itself reports the real problem.
                return null;
            }
        }
    }

    /// <summary>A write-only stream that hands ffmpeg's stdout to the accumulator as it arrives.</summary>
    private sealed class PeakSinkStream(PeakAccumulator peaks) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) => peaks.AddBytes(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer) => peaks.AddBytes(buffer);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            peaks.AddBytes(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            peaks.AddBytes(buffer.AsSpan(offset, count));
            return Task.CompletedTask;
        }

        public override void Flush()
        {
            // Nothing is buffered here.
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
