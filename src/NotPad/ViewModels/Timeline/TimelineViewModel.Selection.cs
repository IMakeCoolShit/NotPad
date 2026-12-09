using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// The one place the timeline's selection and the editor's are kept in step, both ways. Clicking a V1 or A1 clip
/// selects exactly that part (the marks go to its ends, so the part commands act on it and nothing wider); a caption,
/// drawing, voice-over or the music selects that; a cut selects its join. Picking something on the picture or in
/// Changes selects its clip here in turn. After every edit the selection is found again by id, and let go when its clip
/// is gone.
/// </summary>
internal sealed partial class TimelineViewModel
{
    private bool _bridging;

    /// <summary>Selects <paramref name="clip"/> (null: nothing), here and in the editor; a locked track's clips can't be.</summary>
    public void Select(TimelineClipViewModel? clip)
    {
        if (clip?.Track.IsLocked == true)
        {
            return;
        }

        var previous = SelectedClip;
        _bridging = true;
        try
        {
            SetSelected(clip);
            SelectedCut = null;
            SelectedKeyframeId = null;
            var track = clip?.Item.Track;
            if (track is not (SequenceTrackKind.Text or SequenceTrackKind.Effects))
            {
                _editor.SelectedLookId = null;
            }

            if (track != SequenceTrackKind.Voice)
            {
                _editor.SelectedVoiceId = null;
            }

            if (track != SequenceTrackKind.Music)
            {
                _editor.IsMusicSelected = false;
            }

            switch (track)
            {
                case SequenceTrackKind.Video or SequenceTrackKind.RecordingSound:
                    _editor.SelectPart(clip!.Part!.Source);
                    break;
                case SequenceTrackKind.Text or SequenceTrackKind.Effects:
                    ClearMarks();
                    _editor.SelectedLookId = clip!.Id;
                    break;
                case SequenceTrackKind.Voice:
                    ClearMarks();
                    _editor.SelectedVoiceId = clip!.Id;
                    break;
                case SequenceTrackKind.Music:
                    ClearMarks();
                    _editor.IsMusicSelected = true;
                    break;
                default:
                    // Letting go of a part lets go of its marks; marks set by hand (I and O) stay.
                    if (previous?.Part is { } part && MarksAre(part.Source))
                    {
                        ClearMarks();
                    }

                    break;
            }
        }
        finally
        {
            _bridging = false;
        }
    }

    /// <summary>Selects the cut <paramref name="cut"/> between two V1 clips (null: nothing), to change its transition.</summary>
    public void SelectCut(SequenceCut? cut)
    {
        if (cut != null && TrackOf(SequenceTrackKind.Video).IsLocked)
        {
            return;
        }

        Select(null);
        SelectedCut = cut;
        if (cut != null && _editor.Joins.FirstOrDefault(join => join.AtMs == cut.JoinSourceMs) is { } join)
        {
            _editor.SelectedJoin = join;
        }
    }

    /// <summary>Selects the frame's aim <paramref name="aimId"/> (a diamond on V1; null: nothing).</summary>
    public void SelectKeyframe(Guid? aimId)
    {
        if (aimId != null && TrackOf(SequenceTrackKind.Video).IsLocked)
        {
            return;
        }

        Select(null);
        SelectedKeyframeId = aimId;
    }

    /// <summary>The editor's selection changed elsewhere (the picture, Changes, the marks): the timeline follows.</summary>
    private void FollowEditorSelection()
    {
        if (_bridging || _disposed)
        {
            return;
        }

        SetSelected(EditorSelection());
    }

    /// <summary>After a new layout: the same things selected, found again by id; anything gone is let go.</summary>
    private void ResolveSelection()
    {
        if (SelectedCut is { } cut)
        {
            SelectedCut = Layout.CutAt(cut.JoinSourceMs);
        }

        if (SelectedKeyframeId is { } aim && Layout.Keyframes.All(keyframe => keyframe.AimId != aim))
        {
            SelectedKeyframeId = null;
        }

        SetSelected(EditorSelection());
    }

    /// <summary>The clip the editor's own selection is: a look, a voice-over, the music, or the part the marks are exactly on.</summary>
    private TimelineClipViewModel? EditorSelection()
    {
        if (_editor.SelectedLookId is { } look)
        {
            return TrackOf(SequenceTrackKind.Text).Find(look) ?? TrackOf(SequenceTrackKind.Effects).Find(look);
        }

        if (_editor.SelectedVoiceId is { } voice)
        {
            return TrackOf(SequenceTrackKind.Voice).Find(voice);
        }

        if (_editor.IsMusicSelected)
        {
            return TrackOf(SequenceTrackKind.Music).Find(SequenceLayout.MusicId);
        }

        if (_editor.InMs is not { } inMs || _editor.OutMs is not { } outMs || outMs <= inMs)
        {
            return null;
        }

        // The part's sound stays selected as its sound, not its picture, while it is the same part.
        TimeRange marked = new(inMs, outMs);
        return SelectedClip is { Part: { } part } selected && part.Source == marked && selected.Track.Clips.Contains(selected)
            ? selected
            : TrackOf(SequenceTrackKind.Video).Find(SequenceLayout.PartId(marked));
    }

    private void SetSelected(TimelineClipViewModel? clip)
    {
        if (SelectedClip != null && SelectedClip != clip)
        {
            SelectedClip.IsSelected = false;
        }

        if (clip != null)
        {
            clip.IsSelected = true;
            SelectedCut = null;
            SelectedKeyframeId = null;
        }

        SelectedClip = clip;
        RaiseCommandsChanged();
    }

    private bool MarksAre(TimeRange range) => _editor.InMs == range.StartMs && _editor.OutMs == range.EndMs;

    private void ClearMarks()
    {
        if (_editor.InMs.HasValue || _editor.OutMs.HasValue)
        {
            _editor.ClearMarksCommand.Execute(null);
        }
    }
}
