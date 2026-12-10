using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class VideoEditorViewModel
{
    private const long NO_FRAME_SHOWN = long.MinValue;

    /// <summary>How far a frame step moves past the video's end, where there are no frames: one at thirty a second.</summary>
    private const long TAIL_STEP_MS = 33;

    /// <summary>Shift+Left/Right: a second at a time, where stepping frames would take too long.</summary>
    private const long JUMP_MS = 1_000;

    /// <summary>The most a part is slowed (½x plays each source millisecond for two): how far one frame can reach in the result.</summary>
    private const long MAX_SLOW_DOWN = (long)(1 / SpeedRange.SLOW_MOTION);

    private const string SPEED_TIP = "Playback speed: Shift+, slower · Shift+. faster · L again while playing, faster";

    private long _shownFrameKey = NO_FRAME_SHOWN;
    private int _shownLooksKey;

    /// <summary>
    /// The speeds offered, the same for a .nxrec and an MP4: half to double, which an MP4's sound can follow with its
    /// pitch kept. Saving is unaffected; this is how fast the preview plays.
    /// </summary>
    private static readonly IReadOnlyList<PlaybackSpeedOption> _speedOptions =
    [
        new(0.5d, "0.5x"),
        new(0.75d, "0.75x"),
        PlaybackSpeedOption.Normal,
        new(1.25d, "1.25x"),
        new(1.5d, "1.5x"),
        new(2d, "2x")
    ];

    /// <summary>How fast playback runs; changing it while playing carries on from the same moment.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SlowerCommand), nameof(FasterCommand))]
    public partial PlaybackSpeedOption SelectedSpeed { get; set; } = PlaybackSpeedOption.Normal;

    /// <summary>The speeds offered; see the list itself.</summary>
    public IReadOnlyList<PlaybackSpeedOption> SpeedOptions => _speedOptions;

    public string SpeedToolTip => SPEED_TIP;

    private int SpeedIndex => Math.Max(0, IndexOfSpeed(SelectedSpeed));

    [RelayCommand(CanExecute = nameof(CanGoSlower))]
    private void Slower() => SelectedSpeed = SpeedOptions[Math.Max(0, SpeedIndex - 1)];

    [RelayCommand(CanExecute = nameof(CanGoFaster))]
    private void Faster() => SelectedSpeed = SpeedOptions[Math.Min(SpeedOptions.Count - 1, SpeedIndex + 1)];

    private bool CanGoSlower() => SpeedIndex > 0;

    private bool CanGoFaster() => SpeedIndex < SpeedOptions.Count - 1;

    private static int IndexOfSpeed(PlaybackSpeedOption? speed)
    {
        for (var index = 0; index < _speedOptions.Count; index++)
        {
            if (_speedOptions[index].Value == speed?.Value)
            {
                return index;
            }
        }

        return -1;
    }

    partial void OnSelectedSpeedChanged(PlaybackSpeedOption value)
    {
        // A combo box clearing its selection must not leave playback without a speed.
        if (value == null || IndexOfSpeed(value) < 0)
        {
            SelectedSpeed = PlaybackSpeedOption.Normal;
            return;
        }

        _clock.Speed = _tailMs != null ? value.Value : ClockSpeedAt((long)PositionMs);
        if (IsStreaming)
        {
            RestartStream();
        }
    }

    /// <summary>
    /// Home: back to the start of the video as it plays on the timeline, the first kept moment of the part played first,
    /// not the recording's first moment, which a trim may have cut.
    /// </summary>
    [RelayCommand]
    private void GoToStart() => SeekInResult(0);

    /// <summary>End: on to the last moment of the video as it plays on the timeline.</summary>
    [RelayCommand]
    private void GoToEnd() => SeekInResult(Edits?.ResultDurationMs ?? (long)DurationMs);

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
        if (_tailMs is { } tail && Edits is { } edits)
        {
            EnterTail(edits, tail);
        }
        else
        {
            SetPosition(PositionMs);
        }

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

        // Past the video's end, on through the black there; at the result's very end, back to the start.
        if (_tailMs is { } tail && tail < Edits.ResultDurationMs)
        {
            Play();
            return;
        }

        // From a cut, or the very end, start at the next kept moment, or back at the start of the result.
        var from = Edits.NextKeptMs((long)PositionMs);
        if (from == null || from >= LastShownMs(Edits.Runs[^1], Edits.SourceDurationMs))
        {
            from = Edits.Runs[0].StartMs;
        }

        SetPosition(from.Value);
        Play();
    }

    /// <summary>
    /// L, the shuttle's forward key: plays from the playhead; pressed again while playing, a step faster each time, up
    /// to double speed.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanPlay))]
    private void ShuttleForward()
    {
        if (!IsPlaying)
        {
            TogglePlay();
            return;
        }

        if (CanGoFaster())
        {
            Faster();
        }
    }

    /// <summary>K, the shuttle's stop: pauses where it is; does nothing when already paused.</summary>
    [RelayCommand]
    private void ShuttleStop() => Pause();

    /// <summary>
    /// J, the shuttle's back key. Pictures cannot be played backwards, so: playing faster than normal it slows down a
    /// step (undoing L), otherwise it pauses and goes back a second, so holding it down rewinds.
    /// </summary>
    [RelayCommand]
    private void ShuttleBack()
    {
        if (IsPlaying && SelectedSpeed.Value > PlaybackSpeedOption.Normal.Value)
        {
            Slower();
            return;
        }

        JumpBy(-JUMP_MS);
    }

    [RelayCommand]
    private void StepForward() => StepBy(1);

    [RelayCommand]
    private void StepBack() => StepBy(-1);

    [RelayCommand]
    private void JumpForward() => JumpBy(JUMP_MS);

    [RelayCommand]
    private void JumpBack() => JumpBy(-JUMP_MS);

    /// <summary>To the next clip edge, marker or mark after the playhead on the timeline, or the end.</summary>
    [RelayCommand]
    private void NextEditPoint()
    {
        var here = PlayheadResultMs;
        var end = Edits?.ResultDurationMs ?? (long)DurationMs;
        PauseAndSeekInResult(EditPoints().Where(point => point > here + 1).DefaultIfEmpty(end).Min());
    }

    /// <summary>To the previous clip edge, marker or mark before the playhead on the timeline, or the start.</summary>
    [RelayCommand]
    private void PreviousEditPoint()
    {
        var here = PlayheadResultMs;
        PauseAndSeekInResult(EditPoints().Where(point => point < here - 1).DefaultIfEmpty(0).Max());
    }

    /// <summary>
    /// Where something changes, in result time as the timeline shows it: both ends of every clip on V1 (so each split
    /// and each moved part is a stop), the markers on the ruler (one cut away, at its cut) and the marks.
    /// </summary>
    private IEnumerable<long> EditPoints()
    {
        if (Edits is not { } edits)
        {
            yield break;
        }

        foreach (var item in Timeline.Layout.ItemsOn(SequenceTrackKind.Video))
        {
            yield return item.Result.StartMs;
            yield return item.Result.EndMs;
        }

        foreach (var marker in edits.Markers)
        {
            if (edits.ToResultMsAtCut(marker.AtMs) is { } at)
            {
                yield return at;
            }
        }

        if (InMs is { } inMs && edits.ToResultMs(inMs) is { } inAt)
        {
            yield return inAt;
        }

        if (OutMs is { } outMs && edits.ToResultMsAtCut(outMs) is { } outAt)
        {
            yield return outAt;
        }
    }

    /// <summary>
    /// Shift+Left/Right and J: a second along the timeline, so a jump across a cut or into a moved part lands where the
    /// video plays a second on, not a second on in the recording.
    /// </summary>
    private void JumpBy(long deltaMs)
    {
        if (_frames == null)
        {
            return;
        }

        if (Edits == null)
        {
            JumpTo(PositionMs + deltaMs);
            return;
        }

        PauseAndSeekInResult(PlayheadResultMs + deltaMs);
    }

    private void PauseAndSeekInResult(long resultMs)
    {
        if (_frames == null)
        {
            return;
        }

        Pause();
        SeekInResult(resultMs);
    }

    /// <summary>Moves the playhead to <paramref name="resultMs"/> of the result; before the recording is open, of the recording.</summary>
    private void SeekInResult(long resultMs)
    {
        if (Edits == null)
        {
            SetPosition(resultMs);
            return;
        }

        SeekToResult(resultMs);
    }

    /// <summary>
    /// Where a kept part is shown ending: its last kept frame, since a range excludes its end and the moment after it
    /// is cut; a part running to the end of the recording ends on the end itself.
    /// </summary>
    private static long LastShownMs(TimeRange range, long sourceDurationMs) =>
        range.EndMs < sourceDurationMs ? Math.Max(range.StartMs, range.EndMs - 1) : range.EndMs;

    private void JumpTo(double positionMs)
    {
        if (_frames == null)
        {
            return;
        }

        Pause();
        SetPosition(positionMs);
    }

    private void StepBy(int direction)
    {
        if (_frames == null)
        {
            return;
        }

        Pause();
        if (_tailMs is { } tail)
        {
            SeekToResult(tail + (direction * TAIL_STEP_MS));
            return;
        }

        var from = (long)PositionMs;
        var to = _frames.StepMs(from, direction);

        // The next frame in the recording is the next one on the timeline unless the step crosses a cut or a moved part's
        // edge: then the frame a step along the timeline is shown instead.
        if (Edits is { } edits && to != from && !StepsAlongTheResult(edits, from, to, direction))
        {
            SeekToResult(PlayheadResultMs + (direction * Math.Abs(to - from)));
            return;
        }

        SetPosition(to);
    }

    /// <summary>
    /// True when the recording's frame at <paramref name="toMs"/> plays just after (or before) <paramref name="fromMs"/>'s
    /// in the result; false across a cut, a moved part's edge, or onto the recording's end after a trimmed end.
    /// </summary>
    private bool StepsAlongTheResult(EditDecisionList edits, long fromMs, long toMs, int direction)
    {
        if (edits.ToResultMs(toMs) is not { } toResult)
        {
            // The recording's very end shows its last frame only when the end was kept.
            return toMs >= edits.SourceDurationMs && edits.Runs[^1].EndMs == edits.SourceDurationMs;
        }

        var moved = toResult - PlayheadResultMs;
        return Math.Sign(moved) == direction && Math.Abs(moved) <= (MAX_SLOW_DOWN * Math.Abs(toMs - fromMs)) + 1;
    }

    private void Play()
    {
        if (_disposed || !CanPlay || Edits == null)
        {
            return;
        }

        IsPlaying = true;
        _clock.Start();
        if (_tailMs == null)
        {
            StartStream();
        }
        else
        {
            StartTailSound();
        }
    }

    private void Pause()
    {
        if (!IsPlaying)
        {
            return;
        }

        StopStream();
        StopTailSound();
        _clock.Stop();
        IsPlaying = false;
    }

    private void SetPosition(double positionMs)
    {
        // A moment of the recording: back on the video from past its end.
        var leftTail = _tailMs != null;
        _tailMs = null;
        if (leftTail)
        {
            StopTailSound();
            _clock.Speed = ClockSpeedAt((long)positionMs);
            OnPropertyChanged(nameof(IsPastVideoEnd));
            OnPropertyChanged(nameof(PlayheadResultMs));
        }

        var clamped = Math.Clamp(positionMs, 0, DurationMs);
        _clock.MoveTo(clamped);
        PositionMs = clamped;
        _preview.Request(clamped);
        if (IsStreaming)
        {
            RestartStream();
        }
    }

    /// <summary>Plays on the window's own frames, so every picture is shown for as long as the next: see <see cref="PlaybackClock.TickOnFrames"/>.</summary>
    public void TickOnScreenFrames(Action<Action<TimeSpan>> requestFrame) => _clock.TickOnFrames(requestFrame);

    private void OnTick()
    {
        if (_disposed || !IsPlaying || Edits == null)
        {
            return;
        }

        if (_tailMs != null)
        {
            TickTail(Edits);
            return;
        }

        if (IsStreaming)
        {
            TickStream();
            return;
        }

        var elapsed = _clock.PositionMs;
        var next = Edits.NextPlayedMs((long)PositionMs, (long)elapsed);
        if (next == null)
        {
            // Past the last part the video plays: on into the black under a caption or effect, else stop on its final
            // moment, as the saved result ends there.
            ReachVideoEnd(Edits);
            return;
        }

        if (next.Value != (long)elapsed)
        {
            // Jumped a cut, or on to the part the result plays next: carry on from there.
            _clock.MoveTo(next.Value);
            elapsed = next.Value;
        }

        // A sped-up part runs the clock faster through it, as the saved result plays it.
        var speed = ClockSpeedAt((long)elapsed);
        if (_clock.Speed != speed)
        {
            _clock.Speed = speed;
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
        if (_disposed || IsStreaming || _frames == null || wanted is not { } positionMs)
        {
            return null;
        }

        // Playing a mostly static recording asks for the same picture every tick; it is already on screen, unless what
        // is drawn on it has changed (a caption coming on, a fade, a box just drawn).
        var frameKey = _tailMs != null ? TAIL_FRAME_KEY : _frames.FrameKeyAt((long)ShownMomentMs(_frames, positionMs));
        return frameKey == _shownFrameKey && LooksKeyAt((long)positionMs) == _shownLooksKey ? null : positionMs;
    }

    /// <summary>
    /// The source moment whose picture the saved video shows where the playhead is (<see cref="SavedFrames"/>), so the
    /// preview is the saved frame; the playhead itself where it is cut, or where a save keeps the video's own frames.
    /// </summary>
    private double ShownMomentMs(IVideoFrameSource frames, double positionMs) =>
        frames.SavedFps is { } fps && Edits is { } edits && SavedFrames.ShownSourceMs(edits, positionMs, fps) is { } shown ? shown : positionMs;

    private async Task LoadPreviewAsync(double positionMs)
    {
        if (_frames is not { } frames)
        {
            return;
        }

        var inTail = _tailMs != null;
        var shownMs = ShownMomentMs(frames, positionMs);
        var frameKey = inTail ? TAIL_FRAME_KEY : frames.FrameKeyAt((long)shownMs);
        var looksKey = LooksKeyAt((long)positionMs);
        PictureMoment? moment = OutputEdits is { } edits && PaintsPicture(edits) ? PreviewMoment(edits, (long)positionMs) : null;
        try
        {
            // Off the UI thread from the start: an MP4 grab starts ffmpeg, and starting a process takes tens of
            // milliseconds that a pause or a seek would otherwise freeze the window for. The looks are drawn there too.
            // Past the video's end there is no frame: black, with the looks drawn on it.
            var encoded = inTail ? null : await Task.Run(() => frames.GetFrameAtAsync(shownMs, _lifetime.Token), _lifetime.Token);
            using var decoded = await Task.Run(
                () =>
                {
                    var image = encoded == null ? BlackPicture() : _codec.Decode(encoded);
                    return moment is { } drawn ? PictureLooksPainter.Apply(image, drawn) : image;
                },
                _lifetime.Token);
            if (_disposed || IsStreaming)
            {
                return;
            }

            var bitmap = BitmapFactory.FromDecodedImage(decoded);
            _shownFrameKey = frameKey;
            _shownLooksKey = looksKey;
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
