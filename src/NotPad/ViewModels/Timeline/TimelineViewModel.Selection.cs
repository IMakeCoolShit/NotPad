using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// The one place the timeline's selection and the editor's are kept in step, both ways. Clicking a V1 or A1 clip
/// selects exactly that part, as a major editor does: no start or end is marked, and the part commands act on it and
/// nothing wider (<see cref="VideoEditorViewModel.SelectedPart"/>); a caption,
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

            if (track is not (SequenceTrackKind.Video or SequenceTrackKind.RecordingSound))
            {
                _editor.SelectedPart = null;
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
                    // Letting go of a clip leaves a start and end marked by hand (I and O) as they are.
                    break;
            }
        }
        finally
        {
            _bridging = false;
        }
    }

    /// <summary>
    /// D: selects the clip under the playhead, V1's first; pressed again, the clip there on the next track, round and
    /// round. The keyboard's way to pick a clip, as a click is the mouse's: Delete, Alt+arrows and the menu then act on it.
    /// </summary>
    [RelayCommand]
    private void SelectAtPlayhead()
    {
        var at = PlayheadMs;
        List<TimelineClipViewModel> under = [.. Tracks.Where(track => !track.IsLocked).SelectMany(track => track.Clips).Where(clip => clip.StartMs <= at && at < clip.EndMs)];
        if (under.Count == 0)
        {
            // At the very end nothing is under the playhead: the clips that end there.
            under = [.. Tracks.Where(track => !track.IsLocked).SelectMany(track => track.Clips).Where(clip => clip.EndMs == at && clip.LengthMs > 0)];
        }

        var index = SelectedClip is { } current ? under.IndexOf(current) : -1;
        Select(index >= 0
            ? under[(index + 1) % under.Count]
            : under.FirstOrDefault(clip => clip.Item.Track == SequenceTrackKind.Video) ?? under.FirstOrDefault());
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
            _bridging = true;
            try
            {
                _editor.SelectedJoin = join;
            }
            finally
            {
                _bridging = false;
            }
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

    /// <summary>
    /// The join picked in the editor (on the Effects page) changed: the timeline selects its cut, so the two show the
    /// same thing. Only while a cut, or nothing, is selected here: a clip or aim picked since stays selected; and only for a
    /// pick, not the list choosing again after an edit.
    /// </summary>
    private void FollowEditorJoin()
    {
        if (_bridging || _disposed || _editor.IsRefreshingJoins || SelectedClip != null || SelectedKeyframeId != null)
        {
            return;
        }

        SelectedCut = _editor.SelectedJoin is { } join ? Layout.CutAt(join.AtMs) : null;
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

    /// <summary>The clip the editor's own selection is: a look, a voice-over, the music, or the part selected.</summary>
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

        if (_editor.SelectedPart is not { } selectedPart)
        {
            return null;
        }

        // The part's sound stays selected as its sound, not its picture, while it is the same part.
        return SelectedClip is { Part: { } part } selected && part.Source == selectedPart && selected.Track.Clips.Contains(selected)
            ? selected
            : TrackOf(SequenceTrackKind.Video).Find(SequenceLayout.PartId(selectedPart));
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

    private void ClearMarks()
    {
        if (_editor.InMs.HasValue || _editor.OutMs.HasValue)
        {
            _editor.ClearMarksCommand.Execute(null);
        }
    }
}
