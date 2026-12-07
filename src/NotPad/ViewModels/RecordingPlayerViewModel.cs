using System.Globalization;
using Avalonia.Media.Imaging;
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
/// Playback is timestamp-driven: duplicate frames are dropped at capture, so one frame can cover ten seconds. The
/// timer computes the elapsed time and asks the reader which frame covers it.
/// </para>
/// <para>
/// Exactly one decode is in flight at a time, so a slow decode repeats a frame instead of building a backlog. One
/// frame is decoded ahead during playback so the cache actually hits.
/// </para>
/// <para>
/// The cache owns every bitmap, never evicts the one on screen (disposing a bound bitmap crashes the next render),
/// and is bounded by bytes as well as entries, since frame size depends on the monitor.
/// </para>
/// <para>
/// A corrupt frame is recorded so it is not retried every tick, and the previous frame stays on screen.
/// </para>
/// </remarks>
internal sealed partial class RecordingPlayerViewModel : ObservableObject, IDisposable
{
    private const int STEP_NOT_SET = -1;
    private const int MILLISECONDS_PER_SECOND = 1000;

    private readonly RecordingReader _reader;
    private readonly IImageCodec _codec;
    private readonly ILogSink _log;
    private readonly PlaybackClock _clock;
    private readonly LatestOnlyLoader<int> _decoder;
    private readonly Dictionary<int, LinkedListNode<FrameEntry>> _cacheIndex = [];
    private readonly LinkedList<FrameEntry> _cacheOrder = [];
    private readonly HashSet<int> _unreadableFrames = [];

    private long _cachedBytes;
    private long _displayedPositionSeconds = -1;
    private int _currentIndex = STEP_NOT_SET;
    private bool _disposed;

    /// <param name="reader">The recording; disposed with the player.</param>
    /// <param name="codec">Decodes the recording's frames.</param>
    /// <param name="log">Where damaged frames are reported.</param>
    /// <param name="time">The playback clock's time; null for the system clock. Tests pass one they move by hand.</param>
    public RecordingPlayerViewModel(RecordingReader reader, IImageCodec codec, ILogSink log, TimeProvider? time = null)
    {
        _reader = reader;
        _codec = codec;
        _log = log;

        DurationMs = Math.Max(reader.DurationMs, 0);
        FrameCount = reader.FrameCount;
        PixelWidth = reader.Width;
        PixelHeight = reader.Height;
        IsTruncated = reader.IsTruncated;

        _clock = new PlaybackClock(time ?? TimeProvider.System, OnTick);
        _decoder = new LatestOnlyLoader<int>(ChooseDecode, DecodeAsync);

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
        _clock.BeginSeek();
        Pause();
    }

    /// <summary>Called by the view when the scrub thumb is released. Resumes if it was playing.</summary>
    /// <remarks>See <see cref="PlaybackClock.EndSeek"/> for why the intent is consumed.</remarks>
    public void EndSeek()
    {
        var resume = _clock.EndSeek();
        SetPosition(PositionMs);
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
        _clock.Dispose();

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

        if (_clock.IsSeeking)
        {
            // Live preview while the thumb is dragged. The clock is already stopped.
            _clock.MoveTo(value);
            RequestFrame(_reader.FindFrameIndexAt((int)value));
        }
    }

    /// <summary>The clock applies the new rate from here rather than rescaling everything already played.</summary>
    partial void OnSpeedChanged(double value)
    {
        _clock.Speed = value;
        OnPropertyChanged(nameof(SpeedText));
    }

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
        _clock.Start();

        // Start reading ahead now rather than waiting for the first tick to find nothing cached.
        _decoder.Pump();
    }

    /// <summary>Stops playback where it is; does nothing when already paused.</summary>
    public void Pause()
    {
        if (!IsPlaying)
        {
            return;
        }

        _clock.Stop();
        IsPlaying = false;
    }

    private void SetPosition(double positionMs)
    {
        var clamped = Math.Clamp(positionMs, 0, DurationMs);
        _clock.MoveTo(clamped);
        PositionMs = clamped;
        RequestFrame(_reader.FindFrameIndexAt((int)clamped));
    }

    private void StepBy(int delta)
    {
        if (FrameCount == 0)
        {
            return;
        }

        Pause();

        // From the frame last asked for, not the one on screen: that only moves once a decode lands,
        // so a press mid-decode, or one after a frame that never decodes, would ask for it again.
        var from = _decoder.Wanted ?? _reader.FindFrameIndexAt((int)PositionMs);

        var index = from + delta;
        while (_unreadableFrames.Contains(index))
        {
            index += delta;
        }

        if (index < 0 || index >= FrameCount)
        {
            index = Math.Clamp(from, 0, FrameCount - 1);
        }

        var timestampMs = _reader.Frames[index].TimestampMs;
        _clock.MoveTo(timestampMs);
        PositionMs = timestampMs;
        RequestFrame(index);
    }

    private void OnTick()
    {
        if (_disposed || !IsPlaying)
        {
            return;
        }

        var elapsed = _clock.PositionMs;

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

        _decoder.Want(index);
        if (index != _currentIndex && _cacheIndex.TryGetValue(index, out var node))
        {
            _cacheOrder.Remove(node);
            _cacheOrder.AddFirst(node);
            _currentIndex = index;
            CurrentFrame = node.Value.Bitmap;
        }

        _decoder.Pump();
    }

    /// <summary>The one decode worth doing next, or null.</summary>
    /// <remarks>
    /// First the frame wanted now (a step or scrub that arrived mid-decode; a paused player has no tick to ask again),
    /// then read-ahead. Each finished decode starts at most one more.
    /// </remarks>
    private int? ChooseDecode(int? wanted)
    {
        if (_disposed || FrameCount == 0)
        {
            return null;
        }

        if (wanted is { } index && index != _currentIndex && !_cacheIndex.ContainsKey(index) && !_unreadableFrames.Contains(index))
        {
            return index;
        }

        if (!IsPlaying || _currentIndex == STEP_NOT_SET)
        {
            return null;
        }

        var next = _currentIndex + 1;
        return next < FrameCount && !_cacheIndex.ContainsKey(next) && !_unreadableFrames.Contains(next) ? next : null;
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

            if (_decoder.Wanted == index)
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
            // Never evict what is on screen, nor the frame just added, which is about to be. Either
            // is a bitmap an Image control holds, and disposing it crashes the next render pass.
            var oldest = _cacheOrder.Last;
            while (oldest != null && (oldest.Value.Index == _currentIndex || oldest.Value.Index == index))
            {
                oldest = oldest.Previous;
            }

            if (oldest == null)
            {
                // Nothing else left to give up, so the cache sits over budget by those two frames.
                break;
            }

            _cacheOrder.Remove(oldest);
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
