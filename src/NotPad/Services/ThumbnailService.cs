using System.Globalization;
using Avalonia.Media.Imaging;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Storage;

namespace NotPad.Services;

/// <summary>Disk-backed and memory-backed thumbnails for attachment tiles.</summary>
/// <remarks>
/// Evicted bitmaps are dropped, not disposed: Avalonia does not reference-count a <c>Bitmap</c>, and an
/// <c>Image</c> still bound to a disposed one throws on the next render. Everything is disposed in
/// <see cref="Dispose"/>, after the windows are gone. Video thumbnails run ffmpeg with a timeout, decode one
/// keyframe scaled to <see cref="THUMBNAIL_DECODE_WIDTH"/>, and a failed file is not retried this session
/// unless it changes (<see cref="ThumbnailFailureCache"/>).
/// </remarks>
internal sealed class ThumbnailService(
    IAppPaths paths,
    IAttachmentFileStore fileStore,
    IImageCodec codec,
    ILogSink log) : IThumbnailService
{
    /// <summary>A stuck decode is killed after this; a healthy keyframe grab takes well under a second.</summary>
    private const int THUMBNAIL_PROCESS_TIMEOUT_MS = 10_000;

    /// <summary>A tenth of the way in, never more than three seconds: past a title fade, before anything slow to reach.</summary>
    private const int THUMBNAIL_MAX_SEEK_MS = 3_000;
    private const int THUMBNAIL_SEEK_DIVISOR = 10;
    private const int THUMBNAIL_MIN_SEEKABLE_MS = 1_000;

    /// <summary>Twice the tile edge, so the codec's own downscale still has detail to work with.</summary>
    private const int THUMBNAIL_DECODE_WIDTH = 320;

    /// <summary>Two per decode times the panel's four concurrent loads is eight threads, not one per core per load.</summary>
    private const int THUMBNAIL_DECODE_THREADS = 2;

    /// <summary>
    /// Marks the thumbnail folder as drawn by the current renderer. Renamed whenever thumbnails would come out
    /// differently, so ones cached the old way are redrawn once. v2: JPEGs turned upright by their EXIF orientation.
    /// </summary>
    private const string CACHE_VERSION_FILE_NAME = ".cache-v2";

    private readonly Lock _gate = new();
    private readonly Lock _cacheVersionGate = new();
    private readonly HashSet<Guid> _skipLogged = [];
    private readonly Dictionary<Guid, LinkedListNode<CacheEntry>> _index = [];
    private readonly LinkedList<CacheEntry> _order = [];
    private bool _disposed;
    private bool _cacheVersionChecked;

    /// <summary>Exposed for tests: whether a broken file is skipped rather than handed to ffmpeg again.</summary>
    internal ThumbnailFailureCache Failures { get; } = new();

    public async Task<Bitmap?> GetThumbnailAsync(Attachment attachment, CancellationToken cancellationToken = default)
    {
        var cached = TryTakeFromCache(attachment.Id);
        if (cached != null)
        {
            return cached;
        }

        var png = await Task.Run(() => LoadOrCreatePngAsync(attachment, cancellationToken), cancellationToken);
        if (png == null)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();

        Bitmap bitmap;
        try
        {
            using MemoryStream buffer = new(png);
            bitmap = new Bitmap(buffer);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or InvalidOperationException)
        {
            // The cached PNG on disk is unreadable to Avalonia's decoder. Dropping it means the
            // next request regenerates from the source rather than failing forever.
            log.Error($"ThumbnailService - Cached thumbnail could not be decoded and was discarded. AttachmentId={attachment.Id}", exception);
            DeleteCachedFile(attachment.Id);
            return null;
        }

        Store(attachment.Id, bitmap);
        return bitmap;
    }

    /// <summary>Renders and caches the PNG on a worker thread. Builds no bitmap, so it is safe there.</summary>
    public Task PrepareThumbnailAsync(Attachment attachment, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_disposed || _index.ContainsKey(attachment.Id))
            {
                // Already resident as a bitmap, so the following GetThumbnailAsync will not touch
                // the disk at all and rendering here would be pure waste.
                return Task.CompletedTask;
            }
        }

        return Task.Run(() => LoadOrCreatePngAsync(attachment, cancellationToken), cancellationToken);
    }

    public void Invalidate(Guid attachmentId)
    {
        lock (_gate)
        {
            if (_index.Remove(attachmentId, out var node))
            {
                _order.Remove(node);
            }

            _skipLogged.Remove(attachmentId);
        }

        Failures.Forget(attachmentId);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;

            foreach (var entry in _order)
            {
                entry.Bitmap.Dispose();
            }

            _order.Clear();
            _index.Clear();
        }
    }

    private Bitmap? TryTakeFromCache(Guid attachmentId)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(attachmentId, out var node))
            {
                return null;
            }

            _order.Remove(node);
            _order.AddFirst(node);
            return node.Value.Bitmap;
        }
    }

    private void Store(Guid attachmentId, Bitmap bitmap)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                bitmap.Dispose();
                return;
            }

            if (_index.TryGetValue(attachmentId, out var existing))
            {
                _order.Remove(existing);
                _index.Remove(attachmentId);
            }

            _index[attachmentId] = _order.AddFirst(new CacheEntry(attachmentId, bitmap));

            while (_order.Count > AppConstants.THUMBNAIL_CACHE_CAPACITY)
            {
                var oldest = _order.Last;
                if (oldest == null)
                {
                    break;
                }

                _order.RemoveLast();
                _index.Remove(oldest.Value.AttachmentId);
            }
        }
    }

    /// <summary>Reads the cached PNG, or renders one. Runs on a worker thread; touches no UI type.</summary>
    private async Task<byte[]?> LoadOrCreatePngAsync(Attachment attachment, CancellationToken cancellationToken)
    {
        EnsureCacheVersion();

        var cachePath = paths.GetThumbnailPath(attachment.Id);

        try
        {
            if (File.Exists(cachePath))
            {
                return await File.ReadAllBytesAsync(cachePath, cancellationToken);
            }
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            // A cache read failure is never fatal — fall through and render it again.
            log.Warn($"ThumbnailService - Cached thumbnail could not be read. AttachmentId={attachment.Id} Reason={exception.Message}");
        }

        if (!AttachmentLocator.Exists(fileStore, attachment))
        {
            log.Warn($"ThumbnailService - Attachment file is missing on disk. AttachmentId={attachment.Id}");
            return null;
        }

        var isVideo = attachment.Kind == AttachmentKind.File && attachment.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
        var source = isVideo || attachment.Kind == AttachmentKind.Recording ? new FileInfo(AttachmentLocator.GetPath(fileStore, attachment)) : null;
        if (source != null && Failures.ShouldSkip(attachment.Id, source.Length, source.LastWriteTimeUtc))
        {
            bool firstSkip;
            lock (_gate)
            {
                firstSkip = _skipLogged.Add(attachment.Id);
            }

            if (firstSkip)
            {
                log.Info($"ThumbnailService - Skipping a file that already failed this session. AttachmentId={attachment.Id}");
            }

            return null;
        }

        byte[]? png;
        try
        {
            png = attachment.Kind switch
            {
                AttachmentKind.Image => RenderImageThumbnail(attachment),
                AttachmentKind.Recording => RenderRecordingThumbnail(attachment),
                AttachmentKind.File when isVideo => await RenderVideoThumbnailAsync(attachment, cancellationToken),
                _ => null
            };
        }
        catch (Exception exception) when (exception
            is ImageDecodeException or RecordingFormatException or IOException or UnauthorizedAccessException or ArgumentException
            or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // Every one of these is an expected shape of "this file is not what it claims": a
            // corrupt first frame, a truncated PNG, a file yanked mid-read. The tile shows a
            // placeholder and the attachment row stays exactly where it is.
            log.Error($"ThumbnailService - Thumbnail could not be rendered. AttachmentId={attachment.Id} Kind={attachment.Kind}", exception);
            RememberFailure(attachment.Id, source, cancellationToken);
            return null;
        }

        if (png == null)
        {
            RememberFailure(attachment.Id, source, cancellationToken);
            return null;
        }

        TryWriteCache(cachePath, png);
        return png;
    }

    /// <summary>Once per session: empties a thumbnail folder drawn by an older renderer, so every tile is redrawn.</summary>
    /// <remarks>
    /// A failure leaves the marker unwritten, so the next session tries again; until then the old thumbnails still show.
    /// </remarks>
    private void EnsureCacheVersion()
    {
        lock (_cacheVersionGate)
        {
            if (_cacheVersionChecked)
            {
                return;
            }

            _cacheVersionChecked = true;
            var marker = Path.Combine(paths.ThumbnailsDirectory, CACHE_VERSION_FILE_NAME);

            try
            {
                if (File.Exists(marker))
                {
                    return;
                }

                Directory.CreateDirectory(paths.ThumbnailsDirectory);
                var removed = 0;
                foreach (var stale in Directory.EnumerateFiles(paths.ThumbnailsDirectory, "*" + AppConstants.PNG_EXTENSION))
                {
                    File.Delete(stale);
                    removed++;
                }

                File.WriteAllBytes(marker, []);
                log.Info($"ThumbnailService - Thumbnails from an older renderer cleared. Removed={removed.ToString(CultureInfo.InvariantCulture)}");
            }
            catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
            {
                log.Warn($"ThumbnailService - Old thumbnails could not be cleared. Reason={exception.Message}");
            }
        }
    }

    /// <summary>A cancelled render (the user switched notes) is not a failure of the file.</summary>
    private void RememberFailure(Guid attachmentId, FileInfo? source, CancellationToken cancellationToken)
    {
        if (source != null && !cancellationToken.IsCancellationRequested)
        {
            Failures.RecordFailure(attachmentId, source.Length, source.LastWriteTimeUtc);
        }
    }

    /// <summary>Reads the source image into one pre-sized buffer and thumbnails it.</summary>
    /// <remarks>
    /// The buffer is sized from the stream up front. An empty <c>MemoryStream</c> doubles as it
    /// fills, so a 256 MB import — the largest the importer accepts — walked from 256 KB to 256 MB
    /// and allocated roughly half a gigabyte of large-object arrays, every one of them garbage.
    /// </remarks>
    private byte[] RenderImageThumbnail(Attachment attachment)
    {
        using var source = AttachmentLocator.OpenRead(fileStore, attachment);

        var capacity = source.CanSeek && source.Length is > 0 and <= int.MaxValue
            ? (int)source.Length
            : 0;

        using MemoryStream buffer = new(capacity);
        source.CopyTo(buffer);
        return codec.MakeThumbnailPng(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), AppConstants.THUMBNAIL_MAX_EDGE);
    }

    /// <summary>One keyframe a little way in, decoded and scaled down by ffmpeg, then thumbnailed like every other tile.</summary>
    private async Task<byte[]?> RenderVideoThumbnailAsync(Attachment attachment, CancellationToken cancellationToken)
    {
        var ffmpeg = Mp4Exporter.FindFfmpeg();
        if (ffmpeg == null)
        {
            return null;
        }

        var path = AttachmentLocator.GetPath(fileStore, attachment);
        long? seekMs = attachment.DurationMs is >= THUMBNAIL_MIN_SEEKABLE_MS
            ? Math.Clamp(attachment.DurationMs.Value / THUMBNAIL_SEEK_DIVISOR, 0, THUMBNAIL_MAX_SEEK_MS)
            : null;

        var png = await GrabFrameAsync(ffmpeg, path, seekMs, attachment.Id, cancellationToken);
        if (png.Length == 0 && seekMs != null && !cancellationToken.IsCancellationRequested)
        {
            // A seek past the last keyframe of a short or damaged file yields nothing; frame 0 still may.
            png = await GrabFrameAsync(ffmpeg, path, null, attachment.Id, cancellationToken);
        }

        return png.Length == 0 ? null : codec.MakeThumbnailPng(png, AppConstants.THUMBNAIL_MAX_EDGE);
    }

    private async Task<byte[]> GrabFrameAsync(string ffmpeg, string path, long? seekMs, Guid attachmentId, CancellationToken cancellationToken)
    {
        List<string> arguments = ["-threads", THUMBNAIL_DECODE_THREADS.ToString(CultureInfo.InvariantCulture)];
        if (seekMs != null)
        {
            arguments.AddRange(["-ss", (seekMs.Value / 1000.0).ToString("0.###", CultureInfo.InvariantCulture)]);
        }

        arguments.AddRange(
        [
            "-skip_frame", "nokey", "-i", path,
            "-frames:v", "1",
            "-vf", string.Create(CultureInfo.InvariantCulture, $"scale='min({THUMBNAIL_DECODE_WIDTH},iw)':-2:flags=fast_bilinear"),
            "-f", "image2", "-c:v", "png", "pipe:1"
        ]);

        using MemoryStream png = new();
        var run = await FfmpegProcess.RunAsync(
            ffmpeg, FfmpegProcess.Quiet([.. arguments]), TimeSpan.FromMilliseconds(THUMBNAIL_PROCESS_TIMEOUT_MS), png, cancellationToken);
        if (png.Length == 0 && !run.Cancelled)
        {
            log.Warn(
                $"ThumbnailService - ffmpeg produced no frame for a video. AttachmentId={attachmentId} SeekMs={seekMs} ExitCode={run.ExitCode} "
                + $"TimedOut={run.TimedOut} Error={run.StderrTail.Trim()}");
        }

        return png.ToArray();
    }

    /// <summary>Thumbnails a recording's first frame without indexing the rest of the file.</summary>
    /// <remarks>
    /// Opening a full reader built the whole frame index — up to tens of milliseconds and hundreds
    /// of megabytes of I/O on a large recording — to reach the frame that sits at byte offset 48.
    /// It was paid the first time the panel showed a recording the user had just stopped, while
    /// they were still looking at it.
    /// </remarks>
    private byte[]? RenderRecordingThumbnail(Attachment attachment)
    {
        var payload = RecordingReader.ReadFirstFramePayload(AttachmentLocator.GetPath(fileStore, attachment));
        if (payload == null)
        {
            log.Warn($"ThumbnailService - Recording has no frames to preview. AttachmentId={attachment.Id}");
            return null;
        }

        return codec.MakeThumbnailPng(payload, AppConstants.THUMBNAIL_MAX_EDGE);
    }

    private void TryWriteCache(string cachePath, byte[] png)
    {
        try
        {
            File.WriteAllBytes(cachePath, png);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            // The thumbnail is already rendered and about to be shown; failing to cache it only
            // costs the next decode, so this must not become the user's problem.
            log.Warn($"ThumbnailService - Thumbnail could not be cached. Path={cachePath} Reason={exception.Message}");
        }
    }

    private void DeleteCachedFile(Guid attachmentId)
    {
        try
        {
            File.Delete(paths.GetThumbnailPath(attachmentId));
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"ThumbnailService - Unreadable cached thumbnail could not be deleted. AttachmentId={attachmentId} Reason={exception.Message}");
        }
    }

    private sealed record CacheEntry(Guid AttachmentId, Bitmap Bitmap);
}
