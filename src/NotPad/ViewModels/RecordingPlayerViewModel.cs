using System.Diagnostics;
using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>Plays back an <c>.nxrec</c> recording: play, pause, scrub, step and speed.</summary>
/// <remarks>
/// <para>
/// <b>Playback is timestamp-driven, never frame-driven.</b> Duplicate frames are elided at
/// capture time, so frame timestamps are deliberately non-uniform — a static screen produces one
/// frame covering ten seconds. Advancing a frame index on a timer would replay that ten seconds
/// in one tick. Instead the timer computes an elapsed time and asks the reader which frame covers
/// it, which handles gaps natively.
/// </para>
/// <para>
/// <b>Exactly one decode is ever in flight.</b> A 16 ms timer against a decode that takes longer
/// than 16 ms would otherwise queue an unbounded pile of stale work, and the player would fall
/// further behind the more it was asked to do. The guard means a slow decode costs a repeated
/// frame, which is invisible, rather than a growing backlog, which is fatal.
/// </para>
/// <para>
/// <b>The cache owns every bitmap and never evicts the one on screen.</b> Disposing a bitmap that
/// is still bound to an <c>Image</c> is an immediate crash on the next render pass, and the
/// visible frame is precisely the one an LRU would consider least recently added right after a
/// seek.
/// </para>
/// <para>
/// <b>The cache is bounded by bytes as well as by entries.</b> An entry count alone costs whatever
/// the user's monitor happens to be: thirty-two 1920x1080 frames are 253 MiB of unmanaged Skia
/// memory, which was five times the figure this class used to claim, and would have been the
/// application's peak working set by a wide margin the moment a recording was opened.
/// </para>
/// <para>
/// <b>One frame is decoded ahead during playback.</b> Without it every tick asked for a frame that
/// had never been decoded, so the cache never hit during ordinary forward playback and each frame
/// arrived a decode-time late. Read-ahead is what makes the memory the cache costs buy anything.
/// </para>
/// <para>
/// <b>A corrupt frame does not stop playback.</b> CRC failures surface in
/// <c>ReadFramePayload</c>, are recorded so the same frame is not retried sixty times a second,
/// and leave the previous frame on screen. The recording exists because something went wrong;
/// refusing to show the ninety per cent that survived would be the wrong call.
/// </para>
/// </remarks>
internal sealed partial class RecordingPlayerViewModel : ObservableObject, IDisposable
{
    private const int TICK_MS = 16;
    private const int STEP_NOT_SET = -1;
    private const int MILLISECONDS_PER_SECOND = 1000;

    private readonly RecordingReader _reader;
    private readonly IImageCodec _codec;
    private readonly ILogSink _log;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = new();
    private readonly Dictionary<int, LinkedListNode<FrameEntry>> _cacheIndex = [];
    private readonly LinkedList<FrameEntry> _cacheOrder = [];
    private readonly HashSet<int> _unreadableFrames = [];

    private double _baseMs;
    private long _cachedBytes;
    private long _displayedPositionSeconds = -1;
    private int _currentIndex = STEP_NOT_SET;
    private int _wantedIndex = STEP_NOT_SET;
    private bool _decodeInFlight;
    private bool _isSeeking;
    private bool _wasPlayingBeforeSeek;
    private bool _disposed;

    public RecordingPlayerViewModel(RecordingReader reader, IImageCodec codec, ILogSink log)
    {
        _reader = reader;
        _codec = codec;
        _log = log;

        DurationMs = Math.Max(reader.DurationMs, 0);
        FrameCount = reader.FrameCount;
        PixelWidth = reader.Width;
        PixelHeight = reader.Height;
        IsTruncated = reader.IsTruncated;

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(TICK_MS) };
        _timer.Tick += OnTick;

        RequestFrame(0);
    }

    public int FrameCount { get; }

    public int PixelWidth { get; }

    public int PixelHeight { get; }

    /// <summary>True when the file was cut short — a crash mid-recording, or a partial copy.</summary>
    public bool IsTruncated { get; }

    public double DurationMs { get; }

    [ObservableProperty]
    public partial Bitmap? CurrentFrame { get; set; }

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty]
    public partial double PositionMs { get; set; }

    [ObservableProperty]
    public partial double Speed { get; set; } = 1.0d;

    /// <summary>The playback rates the transport bar offers.</summary>
    public IReadOnlyList<PlaybackSpeedOption> SpeedOptions { get; } = PlaybackSpeedOption.All;

    /// <summary>The selected rate. Two-way bound to the transport bar's combo box.</summary>
    [ObservableProperty]
    public partial PlaybackSpeedOption SelectedSpeed { get; set; } = PlaybackSpeedOption.Normal;

    public string PositionText => DurationConverter.Format((long)PositionMs);

    public string DurationText => DurationConverter.Format((long)DurationMs);

    public string SpeedText => string.Create(CultureInfo.InvariantCulture, $"{Speed:0.##}x");

    public string DimensionsText => string.Create(CultureInfo.InvariantCulture, $"{PixelWidth} x {PixelHeight}");

    public string TruncatedText => IsTruncated
        ? "This recording was cut short and is missing its ending. Every intact frame is playable."
        : string.Empty;

    /// <summary>Called by the view when the scrub thumb is grabbed. Pauses without losing intent.</summary>
    /// <summary>Jumps to a moment, as a timestamped link asks. Stays paused if paused, plays on if playing.</summary>
    public void SeekTo(double positionMs) => SetPosition(positionMs);

    public void BeginSeek()
    {
        _wasPlayingBeforeSeek = IsPlaying;
        Pause();
        _isSeeking = true;
    }

    /// <summary>Called by the view when the scrub thumb is released. Resumes if it was playing.</summary>
    /// <remarks>
    /// The resume intent is consumed here rather than left set. The view wires this to both
    /// <c>PointerReleased</c> and <c>PointerCaptureLost</c>, so it can run without a matching
    /// <see cref="BeginSeek"/> — and a stale flag then restarted playback the user had paused.
    /// </remarks>
    public void EndSeek()
    {
        _isSeeking = false;
        SetPosition(PositionMs);

        var resume = _wasPlayingBeforeSeek;
        _wasPlayingBeforeSeek = false;

        if (resume)
        {
            Play();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        _clock.Stop();

        // The window is closing, so nothing is bound to these any more and they can go properly
        // rather than waiting on a collection.
        CurrentFrame = null;
        foreach (var entry in _cacheOrder)
        {
            entry.Bitmap.Dispose();
        }

        _cacheOrder.Clear();
        _cacheIndex.Clear();
        _cachedBytes = 0;
        _reader.Dispose();
    }

    partial void OnPositionMsChanged(double value)
    {
        // The readout only ever shows whole seconds, and the clock ticks sixty times a second.
        // Raising it every tick allocated fifty-nine strings and drove fifty-nine layout passes on
        // the slider's thumb for every one that changed anything.
        var seconds = (long)value / MILLISECONDS_PER_SECOND;
        if (seconds != _displayedPositionSeconds)
        {
            _displayedPositionSeconds = seconds;
            OnPropertyChanged(nameof(PositionText));
        }

        if (_isSeeking)
        {
            // Live preview while the thumb is dragged. The clock is already stopped.
            _baseMs = value;
            RequestFrame(_reader.FindFrameIndexAt((int)value));
        }
    }

    /// <summary>
    /// Rebases the clock before the rate changes, so the new speed applies from here rather than
    /// retroactively rescaling everything already played.
    /// </summary>
    partial void OnSpeedChanging(double oldValue, double newValue)
    {
        if (IsPlaying)
        {
            _baseMs += _clock.Elapsed.TotalMilliseconds * oldValue;
            _clock.Restart();
        }
    }

    partial void OnSpeedChanged(double value) => OnPropertyChanged(nameof(SpeedText));

    partial void OnSelectedSpeedChanged(PlaybackSpeedOption value) => Speed = value.Value;

    [RelayCommand]
    private void TogglePlay()
    {
        if (IsPlaying)
        {
            Pause();
            return;
        }

        // Pressing play at the very end restarts, which is what every player does and what a
        // person expects after watching a five-second clip finish.
        if (PositionMs >= DurationMs)
        {
            SetPosition(0);
        }

        Play();
    }

    [RelayCommand]
    private void StepForward() => StepBy(1);

    [RelayCommand]
    private void StepBack() => StepBy(-1);

    private void Play()
    {
        if (_disposed || FrameCount == 0)
        {
            return;
        }

        IsPlaying = true;
        _clock.Restart();
        _timer.Start();

        // Start reading ahead now rather than waiting for the first tick to find nothing cached.
        PumpDecodes();
    }

    private void Pause()
    {
        if (!IsPlaying)
        {
            return;
        }

        _baseMs += _clock.Elapsed.TotalMilliseconds * Speed;
        _clock.Reset();
        _timer.Stop();
        IsPlaying = false;
    }

    private void SetPosition(double positionMs)
    {
        _baseMs = Math.Clamp(positionMs, 0, DurationMs);
        PositionMs = _baseMs;

        if (IsPlaying)
        {
            _clock.Restart();
        }

        RequestFrame(_reader.FindFrameIndexAt((int)_baseMs));
    }

    private void StepBy(int delta)
    {
        if (FrameCount == 0)
        {
            return;
        }

        Pause();

        var index = _currentIndex == STEP_NOT_SET
            ? _reader.FindFrameIndexAt((int)PositionMs)
            : _currentIndex;

        index = Math.Clamp(index + delta, 0, FrameCount - 1);

        _baseMs = _reader.Frames[index].TimestampMs;
        PositionMs = _baseMs;
        RequestFrame(index);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || !IsPlaying)
        {
            return;
        }

        var elapsed = _baseMs + (_clock.Elapsed.TotalMilliseconds * Speed);

        if (elapsed >= DurationMs)
        {
            PositionMs = DurationMs;
            Pause();

            if (FrameCount > 0)
            {
                RequestFrame(FrameCount - 1);
            }

            return;
        }

        PositionMs = elapsed;
        RequestFrame(_reader.FindFrameIndexAt((int)elapsed));
    }

    /// <summary>Shows a frame, decoding it only if the cache does not already have it.</summary>
    private void RequestFrame(int index)
    {
        if (_disposed || FrameCount == 0 || index < 0 || index >= FrameCount)
        {
            return;
        }

        _wantedIndex = index;

        if (index == _currentIndex)
        {
            PumpDecodes();
            return;
        }

        if (_cacheIndex.TryGetValue(index, out var node))
        {
            _cacheOrder.Remove(node);
            _cacheOrder.AddFirst(node);
            _currentIndex = index;
            CurrentFrame = node.Value.Bitmap;
            PumpDecodes();
            return;
        }

        PumpDecodes();
    }

    /// <summary>Starts the one decode that is worth doing next, if none is already running.</summary>
    /// <remarks>
    /// <para>
    /// Two jobs, in priority order. First, the frame that is wanted <i>now</i>: a step or a scrub
    /// that arrived while a decode was in flight used to be dropped outright, and a paused player
    /// has no timer tick to ask again — so the user pressed Step twice and moved one frame.
    /// </para>
    /// <para>
    /// Second, read-ahead. Only one decode ever runs at a time, so this chains rather than piles
    /// up: each finished decode starts at most one more.
    /// </para>
    /// </remarks>
    private void PumpDecodes()
    {
        if (_disposed || _decodeInFlight || FrameCount == 0)
        {
            return;
        }

        if (_wantedIndex != STEP_NOT_SET
            && _wantedIndex != _currentIndex
            && !_cacheIndex.ContainsKey(_wantedIndex)
            && !_unreadableFrames.Contains(_wantedIndex))
        {
            _decodeInFlight = true;
            _ = DecodeAsync(_wantedIndex);
            return;
        }

        if (!IsPlaying || _currentIndex == STEP_NOT_SET)
        {
            return;
        }

        var next = _currentIndex + 1;
        if (next < FrameCount && !_cacheIndex.ContainsKey(next) && !_unreadableFrames.Contains(next))
        {
            _decodeInFlight = true;
            _ = DecodeAsync(next);
        }
    }

    private async Task DecodeAsync(int index)
    {
        try
        {
            // The decoded buffer is pooled, so it is returned the moment the pixels have been
            // copied into the bitmap. Without the using it is never given back and the pool has no
            // effect at all, which at fifteen frames a second is 119 MiB of large-object churn.
            using var decoded = await Task.Run(() =>
            {
                var payload = _reader.ReadFramePayload(index);
                return _codec.Decode(payload);
            });

            if (_disposed)
            {
                return;
            }

            var bitmap = BitmapFactory.FromDecodedImage(decoded);
            Cache(index, bitmap);

            if (_wantedIndex == index)
            {
                _currentIndex = index;
                CurrentFrame = bitmap;
            }
        }
        catch (Exception exception) when (exception is RecordingFormatException or ImageDecodeException)
        {
            // One damaged frame inside an otherwise good recording. Remember it so the timer does
            // not try again sixty times a second, and leave the previous frame on screen.
            _unreadableFrames.Add(index);
            _log.Error($"RecordingPlayer - Frame could not be decoded and was skipped. Index={index}", exception);
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            // The file went away, or the window closed while a read was in flight. Stopping is the
            // only sensible answer and the player is about to be disposed anyway.
            _unreadableFrames.Add(index);
            _log.Error($"RecordingPlayer - Frame read failed. Index={index}", exception);
        }
        catch (Exception exception)
        {
            // Last-resort boundary: this runs unawaited, so anything escaping here would surface
            // as an unobserved task exception with no context. The frame is marked bad and the
            // player keeps going with what it already has on screen.
            _unreadableFrames.Add(index);
            _log.Error($"RecordingPlayer - Frame could not be presented. Index={index}", exception);
        }
        finally
        {
            _decodeInFlight = false;
        }

        // Outside the finally on purpose: every failure above is already handled, and starting the
        // next decode from inside it would run before _decodeInFlight had been cleared.
        PumpDecodes();
    }

    /// <summary>Adds a decoded frame and evicts down to whichever bound binds first.</summary>
    private void Cache(int index, Bitmap bitmap)
    {
        var byteSize = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * CapturedFrame.BYTES_PER_PIXEL;

        _cacheIndex[index] = _cacheOrder.AddFirst(new FrameEntry(index, bitmap, byteSize));
        _cachedBytes += byteSize;

        while (_cacheOrder.Count > AppConstants.DECODED_FRAME_CACHE_CAPACITY
            || _cachedBytes > AppConstants.DECODED_FRAME_CACHE_BYTES)
        {
            var oldest = _cacheOrder.Last;
            if (oldest == null)
            {
                break;
            }

            // Never evict what is on screen. It is the one bitmap an Image control is holding a
            // reference to, and disposing it crashes the next render pass.
            if (oldest.Value.Index == _currentIndex)
            {
                if (_cacheOrder.Count == 1)
                {
                    // Nothing else left to give up, so the cache sits one frame over budget. One
                    // frame is the floor: there has to be something on screen.
                    break;
                }

                _cacheOrder.Remove(oldest);
                _cacheOrder.AddFirst(oldest);
                continue;
            }

            _cacheOrder.RemoveLast();
            _cacheIndex.Remove(oldest.Value.Index);
            _cachedBytes -= oldest.Value.ByteSize;
            oldest.Value.Bitmap.Dispose();
        }
    }

    private sealed record FrameEntry(int Index, Bitmap Bitmap, long ByteSize);
}

/// <summary>One entry in the playback-speed selector.</summary>
/// <remarks>
/// A record rather than a bare <c>double</c> so the combo box can show "0.25x" without a
/// converter, and so the selected item compares by value — a bound <c>double</c> selection
/// silently fails to match when the list and the property disagree by a rounding step.
/// </remarks>
internal sealed record PlaybackSpeedOption(double Value, string Label)
{
    internal static PlaybackSpeedOption Normal { get; } = new(1.0d, "1x");

    internal static IReadOnlyList<PlaybackSpeedOption> All { get; } =
    [
        new(0.25d, "0.25x"),
        new(0.5d, "0.5x"),
        Normal,
        new(2.0d, "2x"),
        new(4.0d, "4x")
    ];
}
