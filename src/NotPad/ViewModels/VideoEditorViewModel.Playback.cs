using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class VideoEditorViewModel
{
    private const long NO_FRAME_SHOWN = long.MinValue;

    private long _shownFrameKey = NO_FRAME_SHOWN;

    /// <summary>Moves the playhead, as the timeline asks. Plays on if playing.</summary>
    public void SeekTo(double positionMs) => SetPosition(positionMs);

    /// <summary>Called by the view when the timeline is grabbed: pauses without losing the intent to play.</summary>
    public void BeginSeek()
    {
        _clock.BeginSeek();
        Pause();
    }

    /// <summary>Called by the view when the timeline is let go. Resumes if it was playing.</summary>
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
        _clock.Start();
    }

    private void Pause()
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
        _preview.Request(clamped);
    }

    private void OnTick()
    {
        if (_disposed || !IsPlaying || Edits == null)
        {
            return;
        }

        var elapsed = _clock.PositionMs;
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
            _clock.MoveTo(next.Value);
            elapsed = next.Value;
        }

        PositionMs = elapsed;
        _preview.Request(elapsed);
    }

    partial void OnPositionMsChanging(double value)
    {
        if (_clock.IsSeeking)
        {
            // Live preview while the timeline is dragged; the clock is already stopped.
            _clock.MoveTo(value);
            _preview.Request(value);
        }
    }

    /// <summary>The moment to fetch next, or null when nothing is wanted or its picture is already on screen.</summary>
    private double? ChoosePreview(double? wanted)
    {
        if (_disposed || _frames == null || wanted is not { } positionMs)
        {
            return null;
        }

        // Playing a mostly static recording asks for the same picture every tick; it is already on screen.
        return _frames.FrameKeyAt((long)positionMs) == _shownFrameKey ? null : positionMs;
    }

    private async Task LoadPreviewAsync(double positionMs)
    {
        if (_frames is not { } frames)
        {
            return;
        }

        var frameKey = frames.FrameKeyAt((long)positionMs);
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
        catch (Exception exception) when (exception is RecordingEditException or ImageDecodeException or ObjectDisposedException or RecordingFormatException)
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
    }
}
