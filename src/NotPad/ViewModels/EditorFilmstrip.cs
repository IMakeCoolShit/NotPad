using Avalonia.Media.Imaging;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// The small pictures along the editor's timeline: fetched one at a time in the background, kept in a bounded cache,
/// and drawn by the timeline as they arrive.
/// </summary>
/// <remarks>
/// <para>
/// The timeline lays its thumbnails on a grid of <see cref="StepFor"/>: <see cref="BASE_STEP_MS"/> doubled until one
/// thumbnail fits a step. Zooming in by two halves the step, so every other thumbnail is already here, and a step not
/// yet fetched is drawn from the coarser grid (<see cref="Find"/>) rather than left blank.
/// </para>
/// <para>
/// Only the thumbnails last asked for (<see cref="Want"/>, the part on screen) are fetched, as runs: the most wanted
/// cell and its missing neighbours on the same grid, in one <see cref="IVideoFrameSource.GetThumbnailsAsync"/> (one
/// ffmpeg for an MP4, not one per picture), drawn as each arrives. A run is stopped as soon as it is not wanted: on
/// <see cref="IsPaused"/> (playing), so playback never competes with it; when the view moves away from it; and on
/// closing. What a run could not deliver is then fetched one at a time; a moment that cannot be shown at all is not
/// asked for again. Each picture is decoded off the UI thread at <see cref="THUMBNAIL_HEIGHT"/>.
/// </para>
/// </remarks>
internal sealed class EditorFilmstrip(IVideoFrameSource frames, ILogSink log) : IDisposable
{
    /// <summary>How tall thumbnails are decoded: sharp on a tall lane at 150% scaling, and small to keep.</summary>
    internal const int THUMBNAIL_HEIGHT = 120;

    /// <summary>The finest thumbnail grid: a tenth of a second.</summary>
    internal const long BASE_STEP_MS = 100;

    /// <summary>How many thumbnails are kept; at about 100 KB each, a few tens of megabytes at most.</summary>
    internal const int CAPACITY = 240;

    /// <summary>How many coarser grids a missing thumbnail may borrow from.</summary>
    private const int FALLBACK_LEVELS = 6;

    /// <summary>The most thumbnails one run fetches: more than a wide screen shows.</summary>
    internal const int MAX_RUN = 32;

    private const double DEFAULT_ASPECT = 16d / 9d;

    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<long, LinkedListNode<(long Key, Bitmap Picture)>> _cache = [];
    private readonly LinkedList<(long Key, Bitmap Picture)> _recent = new();
    private readonly HashSet<long> _failed = [];

    /// <summary>What has been fetched since the last <see cref="Want"/>: more wanted than fit is fetched once, not round and round.</summary>
    private readonly HashSet<long> _fetched = [];

    /// <summary>Moments a run ended short of: fetched one at a time from then on.</summary>
    private readonly HashSet<long> _singly = [];

    /// <summary>The running run's moments not delivered yet.</summary>
    private readonly HashSet<long> _running = [];
    private readonly HashSet<long> _wantedSet = [];
    private long[] _wanted = [];
    private long _wantedStep = BASE_STEP_MS;
    private CancellationTokenSource? _run;
    private bool _pumping;
    private bool _paused;
    private bool _disposed;

    /// <summary>Raised on the UI thread each time a thumbnail arrives; the timeline redraws on it.</summary>
    public event EventHandler? Changed;

    /// <summary>The recording's width over its height, so the timeline can size its thumbnails before any arrive.</summary>
    public double AspectRatio { get; } = frames.Width > 0 && frames.Height > 0 ? (double)frames.Width / frames.Height : DEFAULT_ASPECT;

    /// <summary>The number of thumbnails held now; for tests.</summary>
    internal int Count => _cache.Count;

    /// <summary>True while the filmstrip has thumbnails asked for that it has not fetched yet.</summary>
    internal bool IsBusy => _pumping;

    /// <summary>While true nothing is fetched, and a run under way stops; set while playing. Fetching resumes when cleared.</summary>
    public bool IsPaused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (value)
            {
                _run?.Cancel();
            }
            else
            {
                Pump();
            }
        }
    }

    /// <summary>The grid step for thumbnails <paramref name="msPerThumbnail"/> apart: the finest that is at least that wide.</summary>
    public static long StepFor(double msPerThumbnail)
    {
        var step = BASE_STEP_MS;
        while (step < msPerThumbnail && step < long.MaxValue / 2)
        {
            step *= 2;
        }

        return step;
    }

    /// <summary>
    /// The picture for the grid cell at <paramref name="key"/> on a grid of <paramref name="step"/>, or the one of a
    /// coarser grid that covers it, or null when neither has arrived.
    /// </summary>
    public Bitmap? Find(long key, long step)
    {
        for (var level = 0; level <= FALLBACK_LEVELS && step > 0; level++, step *= 2)
        {
            var cell = key / step * step;
            if (_cache.TryGetValue(cell, out var node))
            {
                return node.Value.Picture;
            }
        }

        return null;
    }

    /// <summary>
    /// The thumbnails to fetch now, most wanted first, all on one grid; replaces any asked for before. Ones already held,
    /// or that failed, are skipped. A run under way is stopped when none of what it has left is wanted any more.
    /// </summary>
    public void Want(IReadOnlyList<long> keys)
    {
        if (_disposed || keys.SequenceEqual(_wanted))
        {
            return;
        }

        _wanted = [.. keys];
        _wantedSet.Clear();
        _wantedSet.UnionWith(_wanted);
        _wantedStep = GridStep(_wanted);
        _fetched.Clear();
        _fetched.UnionWith(_running);
        if (_run != null && !_running.Overlaps(_wantedSet))
        {
            _run.Cancel();
        }

        // What is on screen is what was used last: it is the last to be dropped.
        for (var index = _wanted.Length - 1; index >= 0; index--)
        {
            if (_cache.TryGetValue(_wanted[index], out var node))
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
            }
        }

        Pump();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _lifetime.Cancel();
        foreach (var (_, picture) in _recent)
        {
            picture.Dispose();
        }

        _recent.Clear();
        _cache.Clear();
        _lifetime.Dispose();
    }

    private void Pump()
    {
        if (_pumping || _paused || _disposed)
        {
            return;
        }

        _ = PumpAsync();
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        try
        {
            // Asked for from a redraw: the first fetch starts after it, not inside it.
            await Task.Yield();
            while (!_disposed && !_paused && NextRun() is { } run)
            {
                await FetchRunAsync(run.FirstMs, run.StepMs, run.Count);
            }
        }
        finally
        {
            _pumping = false;
        }
    }

    /// <summary>The grid the wanted moments are on: the smallest gap between two of them.</summary>
    private static long GridStep(long[] keys)
    {
        var step = long.MaxValue;
        for (var index = 1; index < keys.Length; index++)
        {
            var gap = Math.Abs(keys[index] - keys[index - 1]);
            if (gap > 0 && gap < step)
            {
                step = gap;
            }
        }

        // Sorted nearest-the-middle first, neighbours in the list are a cell or two apart; the smallest gap is one cell.
        return step == long.MaxValue ? BASE_STEP_MS : step;
    }

    private bool IsMissing(long key) => !_cache.ContainsKey(key) && !_failed.Contains(key) && !_fetched.Contains(key);

    /// <summary>
    /// The next run to fetch: the most wanted missing moment and the missing ones either side of it on the grid, or that
    /// moment alone when a run has already ended short of it.
    /// </summary>
    private (long FirstMs, long StepMs, int Count)? NextRun()
    {
        foreach (var key in _wanted)
        {
            if (!IsMissing(key))
            {
                continue;
            }

            if (_singly.Contains(key))
            {
                return (key, _wantedStep, 1);
            }

            var step = _wantedStep;
            var first = key;
            var last = key;
            var count = 1;
            while (count < MAX_RUN && IsRunnable(first - step))
            {
                first -= step;
                count++;
            }

            while (count < MAX_RUN && IsRunnable(last + step))
            {
                last += step;
                count++;
            }

            return (first, step, count);
        }

        return null;
    }

    private bool IsRunnable(long key) => key >= 0 && _wantedSet.Contains(key) && IsMissing(key) && !_singly.Contains(key);

    /// <summary>
    /// Fetches a run, keeping each picture as it arrives. Stopped (playing, scrolled away, closing), what it had not
    /// reached is wanted again; ended short, the rest is fetched singly; failed, the moment it failed on is dropped.
    /// </summary>
    private async Task FetchRunAsync(long firstMs, long stepMs, int count)
    {
        for (var index = 0; index < count; index++)
        {
            _running.Add(firstMs + (index * stepMs));
        }

        _fetched.UnionWith(_running);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _run = run;
        var next = firstMs;
        try
        {
            await foreach (var encoded in frames.GetThumbnailsAsync(firstMs, stepMs, count, THUMBNAIL_HEIGHT, run.Token))
            {
                var key = next;
                next += stepMs;
                _running.Remove(key);
                var picture = await DecodeAsync(key, encoded, run.Token);
                if (_disposed)
                {
                    picture?.Dispose();
                    return;
                }

                if (picture == null)
                {
                    _failed.Add(key);
                    continue;
                }

                Keep(key, picture);
                Changed?.Invoke(this, EventArgs.Empty);
            }

            _singly.UnionWith(_running);
        }
        catch (OperationCanceledException)
        {
            // Stopped: what it had not reached is fetched when it is wanted again.
        }
        catch (Exception exception) when (exception is RecordingEditException or RecordingFormatException or ObjectDisposedException
            or InvalidOperationException)
        {
            log.Warn($"VideoEditor - Filmstrip thumbnail could not be shown. PositionMs={next} Reason={exception.Message}");
            _failed.Add(next);
            _running.Remove(next);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            log.Warn($"VideoEditor - Filmstrip thumbnail could not be read. PositionMs={next} Reason={exception.Message}");
            _failed.Add(next);
            _running.Remove(next);
        }
        finally
        {
            _fetched.ExceptWith(_running);
            _running.Clear();
            _run = null;
        }
    }

    /// <summary>One thumbnail decoded off the UI thread; null when it cannot be shown.</summary>
    private async Task<Bitmap?> DecodeAsync(long key, byte[] encoded, CancellationToken token)
    {
        try
        {
            return await Task.Run(
                () =>
                {
                    using MemoryStream stream = new(encoded, writable: false);
                    return Bitmap.DecodeToHeight(stream, THUMBNAIL_HEIGHT, BitmapInterpolationMode.MediumQuality);
                },
                token);
        }
        catch (Exception exception) when (exception is ImageDecodeException or ArgumentException or InvalidOperationException)
        {
            log.Warn($"VideoEditor - Filmstrip thumbnail could not be decoded. PositionMs={key} Reason={exception.Message}");
            return null;
        }
    }

    private void Keep(long key, Bitmap picture)
    {
        if (_cache.TryGetValue(key, out var existing))
        {
            _recent.Remove(existing);
            existing.Value.Picture.Dispose();
        }

        _cache[key] = _recent.AddFirst((key, picture));
        while (_recent.Count > CAPACITY)
        {
            var oldest = _recent.Last!.Value;
            _recent.RemoveLast();
            _cache.Remove(oldest.Key);
            oldest.Picture.Dispose();
        }
    }
}
