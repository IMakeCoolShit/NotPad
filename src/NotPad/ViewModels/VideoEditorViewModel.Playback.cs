using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class VideoEditorViewModel
{
    private const double NOT_REQUESTED = -1;
    private const long NO_FRAME_SHOWN = long.MinValue;

    private double _baseMs;
    private double _wantedMs = NOT_REQUESTED;
    private long _shownFrameKey = NO_FRAME_SHOWN;
    private bool _previewInFlight;
    private bool _isSeeking;
    private bool _wasPlayingBeforeSeek;

    /// <summary>Moves the playhead, as the timeline asks. Plays on if playing.</summary>
    public void SeekTo(double positionMs) => SetPosition(positionMs);

    /// <summary>Called by the view when the timeline is grabbed: pauses without losing the intent to play.</summary>
    public void BeginSeek()
    {
        _wasPlayingBeforeSeek = IsPlaying;
        Pause();
        _isSeeking = true;
    }

    /// <summary>Called by the view when the timeline is let go. Resumes if it was playing.</summary>
    /// <remarks>Consumes the intent, since the view may call this without a matching <see cref="BeginSeek"/>.</remarks>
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

    /// <summary>Plays the kept parts only, skipping what has been cut, as the saved result will.</summary>
    [RelayCommand(CanExecute = nameof(CanPlay))]
    private void TogglePlay()
    {
        if (IsPlaying)
        {
            Pause();
            return;
        }

        if (Edits == null)
        {
            return;
        }

        // From a cut, or the very end, start at the next kept moment, or back at the start of the result.
        var from = Edits.NextKeptMs((long)PositionMs);
        if (from == null || from >= Edits.Kept[^1].EndMs)
        {
            from = Edits.Kept[0].StartMs;
        }

        SetPosition(from.Value);
        Play();
    }

    [RelayCommand]
    private void StepForward() => StepBy(1);

    [RelayCommand]
    private void StepBack() => StepBy(-1);

    private void StepBy(int direction)
    {
        if (_frames == null)
        {
            return;
        }

        Pause();
        SetPosition(_frames.StepMs((long)PositionMs, direction));
    }

    private void Play()
    {
        if (_disposed || !CanPlay || Edits == null)
        {
            return;
        }

        IsPlaying = true;
        _clock.Restart();
        _timer.Start();
    }

    private void Pause()
    {
        if (!IsPlaying)
        {
            return;
        }

        _baseMs += _clock.Elapsed.TotalMilliseconds;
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

        RequestPreview(_baseMs);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed || !IsPlaying || Edits == null)
        {
            return;
        }

        var elapsed = _baseMs + _clock.Elapsed.TotalMilliseconds;
        var next = Edits.NextKeptMs((long)elapsed);
        if (next == null)
        {
            // Past the last kept part: stop on its final moment, as the saved result ends there.
            Pause();
            SetPosition(Edits.Kept[^1].EndMs);
            return;
        }

        if (next.Value > elapsed)
        {
            // Jumped a cut: carry on from the far side of it.
            _baseMs = next.Value;
            _clock.Restart();
            elapsed = next.Value;
        }

        PositionMs = elapsed;
        RequestPreview(elapsed);
    }

    partial void OnPositionMsChanging(double value)
    {
        if (_isSeeking)
        {
            // Live preview while the timeline is dragged; the clock is already stopped.
            _baseMs = value;
            RequestPreview(value);
        }
    }

    /// <summary>Asks for the picture at a moment; only the latest moment asked for is ever shown.</summary>
    /// <remarks>
    /// One request runs at a time and a newer one waits for it rather than cancelling it: an MP4 frame is a whole
    /// ffmpeg run, and cancelling each one as the timeline is dragged would mean none ever finished.
    /// </remarks>
    private void RequestPreview(double positionMs)
    {
        _wantedMs = positionMs;
        PumpPreview();
    }

    private void PumpPreview()
    {
        if (_disposed || _previewInFlight || _frames == null || _wantedMs == NOT_REQUESTED)
        {
            return;
        }

        // Playing a mostly static recording asks for the same picture every tick; it is already on screen.
        var key = _frames.FrameKeyAt((long)_wantedMs);
        if (key == _shownFrameKey)
        {
            return;
        }

        _previewInFlight = true;
        _ = LoadPreviewAsync(_frames, _wantedMs, key);
    }

    private async Task LoadPreviewAsync(IVideoFrameSource frames, double positionMs, long frameKey)
    {
        try
        {
            var encoded = await frames.GetFrameAsync((long)positionMs, _lifetime.Token);
            using var decoded = await Task.Run(() => _codec.Decode(encoded), _lifetime.Token);
            if (_disposed)
            {
                return;
            }

            var bitmap = BitmapFactory.FromDecodedImage(decoded);
            _shownFrameKey = frameKey;
            var previous = Preview;
            Preview = bitmap;
            previous?.Dispose();
        }
        catch (OperationCanceledException)
        {
            // The editor closed while a picture was being fetched.
        }
        catch (Exception exception) when (exception is InvalidOperationException or ImageDecodeException or ObjectDisposedException or RecordingFormatException)
        {
            // One moment that cannot be shown (a damaged frame, a failed grab, the file gone): keep the last picture.
            _shownFrameKey = frameKey;
            Log.Warn($"VideoEditor - Preview frame could not be shown. PositionMs={(long)positionMs} Reason={exception.Message}");
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            _shownFrameKey = frameKey;
            Log.Warn($"VideoEditor - Preview frame could not be read. PositionMs={(long)positionMs} Reason={exception.Message}");
        }
        finally
        {
            _previewInFlight = false;
        }

        // Outside the finally: every failure is handled above, and the next request must see the flag cleared.
        PumpPreview();
    }
}
