using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Media;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// Dragging from the media panel onto the timeline, as in CapCut and Premiere: while a tile is dragged over the tracks a
/// ghost clip shows where it would land, on its own kind of track, snapped like any drag; letting go adds it there as one
/// undo step (<see cref="DropAssetAsync"/>), and where it can't go the ghost says why instead.
/// </summary>
/// <remarks>The view only reports the pointer's moment in result time; the whole decision is here, so it is tested without a pointer.</remarks>
internal sealed partial class TimelineViewModel
{
    private const string DROP_CLIP_FORMAT = "Drop to put “{0}” here";
    private const string DROP_FORMAT = "Drop to add {0} here";
    private const string DROP_TRANSITION_FORMAT = "Drop to put {0} on this cut";
    private const string DROP_TITLE_CARD_TEXT = "Drop to add a title card before the video";
    private const string DROP_END_CARD_TEXT = "Drop to add an end card after the video";
    private const string LOCKED_FORMAT = "{0} is locked: unlock it to drop here";
    private const string SAVING_TEXT = "Wait for the save to finish";
    private const string NO_CUT_TEXT = "Transitions go on a cut between two clips: split the video first (S)";
    private const string NO_TRANSITIONS_TEXT = "Transitions can be added to MP4 videos; this recording is saved as a .nxrec";
    private const string NO_ROOM_TEXT = "There is no video here to put it on";

    /// <summary>The ghost of what is being dragged over the timeline, or null when nothing is.</summary>
    [ObservableProperty]
    public partial TimelineDropPreview? DropPreview { get; private set; }

    /// <summary>
    /// <paramref name="asset"/> dragged over the timeline at <paramref name="resultMs"/>, at
    /// <paramref name="pixelsPerMs"/> for snapping: where it would land and whether it can. The ghost is shown
    /// (<see cref="DropPreview"/>) until <see cref="ClearDropPreview"/> or a drop.
    /// </summary>
    public TimelineDropPreview PreviewDrop(MediaAssetViewModel asset, double resultMs, double pixelsPerMs)
    {
        var preview = PreviewFor(asset, resultMs, pixelsPerMs);
        DropPreview = preview;
        return preview;
    }

    /// <summary>The drag left the timeline or ended: no ghost.</summary>
    public void ClearDropPreview() => DropPreview = null;

    /// <summary>Lets go of what <paramref name="preview"/> shows: adds it where the ghost was, if it could go there.</summary>
    public async Task<bool> DropAsync(TimelineDropPreview preview)
    {
        ClearDropPreview();
        return preview.IsAccepted && await DropAssetAsync(preview.Asset, preview.Track, preview.DropMs);
    }

    private TimelineDropPreview PreviewFor(MediaAssetViewModel asset, double resultMs, double pixelsPerMs)
    {
        var track = asset.Target;
        var duration = Layout.DurationMs;
        var at = Math.Clamp(double.IsFinite(resultMs) ? resultMs : 0, 0, duration);
        TimelineDropPreview Refused(string text, double start, double end) => new(asset, track, start, end, at, IsAccepted: false, text);
        if (_editor.IsSaving || _editor.Edits is not { } edits)
        {
            return Refused(SAVING_TEXT, at, at);
        }

        if (TrackOf(track).IsLocked)
        {
            return Refused(string.Format(CultureInfo.CurrentCulture, LOCKED_FORMAT, TrackOf(track).Name), at, at + NEW_LOOK_MS);
        }

        var snapped = Math.Clamp(Snap(at, pixelsPerMs), 0, duration);
        var added = string.Format(CultureInfo.CurrentCulture, DROP_FORMAT, asset.Name);
        switch (asset.Kind)
        {
            case MediaAssetKind.Clip or MediaAssetKind.ImportClip:
                {
                    // Into V1 between the clips the pointer is between; the clips after it make room.
                    var place = PlaceAt(at);
                    var clips = TrackOf(SequenceTrackKind.Video).Clips;
                    var start = place < clips.Count ? clips[place].StartMs : duration;
                    var length = (asset.Payload as ClipChoiceItem)?.Choice is { } choice
                        ? choice.Kind == ClipKind.Picture ? ClipReel.PICTURE_MS : choice.LengthMs ?? NEW_LOOK_MS
                        : NEW_LOOK_MS;
                    return new(asset, track, start, start + length, at, IsAccepted: true,
                        string.Format(CultureInfo.CurrentCulture, DROP_CLIP_FORMAT, asset.Name), IsInsert: true);
                }

            case MediaAssetKind.MusicFile:
                return _editor.CanAddMusic
                    ? new(asset, track, snapped, duration, snapped, IsAccepted: true, added)
                    : Refused(_editor.AddMusicToolTip, snapped, duration);
            case MediaAssetKind.VoiceFile or MediaAssetKind.RecordVoice:
                return _editor.CanAddVoice
                    ? new(asset, track, snapped, snapped + NEW_LOOK_MS, snapped, IsAccepted: true, added)
                    : Refused(_editor.AddVoiceToolTip, snapped, snapped + NEW_LOOK_MS);
            case MediaAssetKind.TitleCard:
                return new(asset, track, 0, Math.Min(duration, NEW_LOOK_MS), snapped, IsAccepted: true, DROP_TITLE_CARD_TEXT);
            case MediaAssetKind.EndCard:
                return new(asset, track, Math.Max(0, duration - NEW_LOOK_MS), duration, snapped, IsAccepted: true, DROP_END_CARD_TEXT);
            case MediaAssetKind.Transition:
                {
                    if (!_editor.IsVideoSource)
                    {
                        return Refused(NO_TRANSITIONS_TEXT, at, at);
                    }

                    if (Layout.NearestCut(at) is not { } cut)
                    {
                        return Refused(NO_CUT_TEXT, at, at);
                    }

                    var half = (edits.TransitionAt(cut.JoinSourceMs)?.LengthMs ?? JoinTransition.DEFAULT_MS) / 2.0;
                    return new(asset, track, cut.AtResultMs - half, cut.AtResultMs + half, cut.AtResultMs, IsAccepted: true,
                        string.Format(CultureInfo.CurrentCulture, DROP_TRANSITION_FORMAT, asset.Name));
                }

            default:
                // Text and effects: from the drop for a few seconds, wherever on the timeline it lands.
                return LookResultAt(snapped, track == SequenceTrackKind.Text ? edits.ResultDurationMs : edits.VideoDurationMs) is { } span
                    ? new(asset, track, span.StartMs, span.EndMs, span.StartMs, IsAccepted: true, added)
                    : Refused(NO_ROOM_TEXT, snapped, snapped + NEW_LOOK_MS);
        }
    }

    /// <summary>
    /// Where on the timeline a caption or effect dropped at <paramref name="resultMs"/> goes: from there for a few
    /// seconds, over cuts and moved parts alike, shorter where <paramref name="endMs"/> (the result's end for a caption,
    /// the video's for an effect) comes first; right at the end, the few seconds before it.
    /// </summary>
    private static TimeRange? LookResultAt(double resultMs, long endMs)
    {
        if (endMs <= 0)
        {
            return null;
        }

        var anchor = (long)Math.Round(Math.Clamp(resultMs, 0, endMs - 1));
        var end = Math.Min(endMs, anchor + NEW_LOOK_MS);
        var start = end - anchor >= MIN_LOOK_MS ? anchor : Math.Max(0, end - NEW_LOOK_MS);
        return end > start ? new TimeRange(start, end) : null;
    }
}
