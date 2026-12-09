using NotPad.Core.Imaging;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// The playhead past the video's end: where a caption or effect runs on past it, the result goes on black under it, as
/// CapCut lengthens a project (<see cref="EditDecisionList.TailMs"/>). There is no moment of the recording there, so the
/// playhead keeps its own place on the timeline, the recording's position stays on the video's last moment, and the
/// preview shows black with the looks drawn on it. Playing runs the clock through it at the chosen speed.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    /// <summary>The frame key of the black picture past the video's end, unlike any frame of the recording.</summary>
    private const long TAIL_FRAME_KEY = long.MinValue + 1;

    private const int BGRA_BYTES_PER_PIXEL = 4;
    private const byte OPAQUE = 255;

    /// <summary>Where the playhead is on the timeline while past the video's end; null while on the video.</summary>
    private double? _tailMs;

    /// <summary>True while the playhead is past the video's end, on black under a caption or effect.</summary>
    public bool IsPastVideoEnd => _tailMs != null;

    /// <summary>
    /// Puts the playhead at <paramref name="resultMs"/>, past the video's end: playing carries on through the black there,
    /// with no stream (there is nothing of the recording to play).
    /// </summary>
    private void EnterTail(EditDecisionList edits, double resultMs)
    {
        if (IsStreaming)
        {
            StopStreamCore();
        }

        _tailMs = Math.Clamp(resultMs, edits.VideoDurationMs, edits.ResultDurationMs);
        PositionMs = LastShownMs(edits.Runs[^1], edits.SourceDurationMs);
        _clock.MoveTo(_tailMs.Value);
        _clock.Speed = SelectedSpeed.Value;
        RaiseTailMoved();
    }

    /// <summary>A tick while playing past the video's end: on to the result's end, where it stops.</summary>
    private void TickTail(EditDecisionList edits)
    {
        var at = Math.Min(_clock.PositionMs, edits.ResultDurationMs);
        _tailMs = at;
        if (at >= edits.ResultDurationMs)
        {
            Pause();
            _clock.MoveTo(at);
        }

        RaiseTailMoved();
    }

    /// <summary>The playback reached the video's end: on into the black under a caption or effect, else stopped there.</summary>
    private void ReachVideoEnd(EditDecisionList edits)
    {
        if (edits.TailMs <= 0)
        {
            Pause();
            SetPosition(LastShownMs(edits.Runs[^1], edits.SourceDurationMs));
            return;
        }

        EnterTail(edits, edits.VideoDurationMs);
    }

    /// <summary>The edit changed: a playhead past the video's end stays there if the black is still there, else goes to the video's end.</summary>
    private void KeepTailInStep(EditDecisionList? edits)
    {
        if (_tailMs is not { } tail)
        {
            return;
        }

        if (edits is not { TailMs: > 0 })
        {
            _tailMs = null;
            if (edits != null)
            {
                SetPosition(LastShownMs(edits.Runs[^1], edits.SourceDurationMs));
            }

            RaiseTailMoved();
            return;
        }

        EnterTail(edits, tail);
    }

    private void RaiseTailMoved()
    {
        OnPropertyChanged(nameof(PlayheadResultMs));
        OnPropertyChanged(nameof(LookPositionMs));
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(RecordingPositionText));
        OnPropertyChanged(nameof(IsPastVideoEnd));
        _preview.Request(PositionMs);
    }

    /// <summary>A black picture the recording's size: what shows past the video's end, for the looks to be drawn on.</summary>
    private DecodedImage BlackPicture()
    {
        var (width, height) = (Math.Max(1, _pictureSize.Width), Math.Max(1, _pictureSize.Height));
        var stride = width * BGRA_BYTES_PER_PIXEL;
        var length = stride * height;
        var buffer = DecodedImage.RentBuffer(length);
        Array.Clear(buffer, 0, length);
        for (var alpha = BGRA_BYTES_PER_PIXEL - 1; alpha < length; alpha += BGRA_BYTES_PER_PIXEL)
        {
            buffer[alpha] = OPAQUE;
        }

        return new DecodedImage(width, height, stride, buffer, length);
    }
}
