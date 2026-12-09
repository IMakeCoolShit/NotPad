using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// The timeline's right-click menu, as a major editor has it: a right-click selects what is under the pointer, then the
/// menu offers what can be done to that. A V1 or A1 clip offers split, delete, keep only, speed, mute, join and order;
/// a caption, drawing or voice-over offers duplicate and delete; a cut offers its transitions, joining and bringing
/// back what was removed there; the ruler or an empty stretch offers splitting at the playhead and zooming.
/// </summary>
internal sealed partial class TimelineViewModel
{
    /// <summary>What the menu was opened over.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MenuOnPart), nameof(MenuOnItem), nameof(MenuOnCut), nameof(MenuOnEmpty), nameof(MenuOffersDuplicate))]
    public partial TimelineMenuTarget MenuTarget { get; private set; }

    /// <summary>True when the menu is for a V1 or A1 clip.</summary>
    public bool MenuOnPart => MenuTarget == TimelineMenuTarget.Part;

    /// <summary>True when the menu is for a caption, drawing, voice-over or the music.</summary>
    public bool MenuOnItem => MenuTarget == TimelineMenuTarget.Item;

    /// <summary>True when the menu is for a cut between two V1 clips.</summary>
    public bool MenuOnCut => MenuTarget == TimelineMenuTarget.Cut;

    /// <summary>True when the menu is for the ruler or an empty stretch of a track.</summary>
    public bool MenuOnEmpty => MenuTarget == TimelineMenuTarget.Empty;

    /// <summary>True when the menu's clip can be copied: a caption, drawing or voice-over.</summary>
    public bool MenuOffersDuplicate => MenuOnItem && DuplicateCommand.CanExecute(null);

    /// <summary>True when the menu's cut joins two parts that follow on in the recording, so they can become one again.</summary>
    public bool MenuCutCanJoin => SelectedCut is { IsSplitOnly: true };

    /// <summary>True when something was removed at the menu's cut, so it can be brought back.</summary>
    public bool MenuCutCanRestore => SelectedCut is { } cut && _editor.Edits?.RemovedAfter(cut.Before) != null;

    /// <summary>True when the menu's cut has a transition on it, which it can take away.</summary>
    public bool MenuCutHasTransition => SelectedCut is { Transition: not null };

    /// <summary>The marker the menu was opened on (on the ruler, or an empty stretch under it), or null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MenuOnMarker))]
    public partial TimelineMarkerViewModel? MenuMarker { get; private set; }

    /// <summary>True when the menu was opened on a marker, so it can take it away.</summary>
    public bool MenuOnMarker => MenuMarker != null;

    /// <summary>
    /// A right-click at <paramref name="resultMs"/> over <paramref name="clip"/>, <paramref name="cut"/> or neither:
    /// selects it, as a major editor does, and gets the menu ready for it. False when the menu has nothing to offer
    /// (nothing loaded, or saving).
    /// </summary>
    /// <param name="clip">The clip under the pointer, or null.</param>
    /// <param name="cut">The cut under the pointer, or null.</param>
    /// <param name="resultMs">Where the pointer is, in result time.</param>
    /// <param name="markerReachMs">How near a marker has to be to the pointer for the menu to be on it.</param>
    public bool OpenMenu(TimelineClipViewModel? clip, SequenceCut? cut, double resultMs, double markerReachMs = 0)
    {
        if (_editor.Edits is not { } edits || _editor.IsSaving)
        {
            return false;
        }

        MenuMarker = clip == null && cut == null ? MarkerNear(resultMs, markerReachMs) : null;

        long sourceMs;
        if (cut != null)
        {
            SelectCut(cut);
            sourceMs = cut.JoinSourceMs;
            MenuTarget = TimelineMenuTarget.Cut;
        }
        else if (clip != null && !clip.Track.IsLocked)
        {
            Select(clip);
            sourceMs = clip.Part is { } part ? part.ToSourceMs(resultMs) : edits.ToSourceMs((long)Math.Round(resultMs));
            MenuTarget = clip.Part != null ? TimelineMenuTarget.Part : TimelineMenuTarget.Item;
        }
        else
        {
            sourceMs = edits.ToSourceMs((long)Math.Round(resultMs));
            MenuTarget = TimelineMenuTarget.Empty;
        }

        _editor.OpenMenuAt(sourceMs, 0);
        OnPropertyChanged(nameof(MenuOffersDuplicate));
        OnPropertyChanged(nameof(MenuCutCanJoin));
        OnPropertyChanged(nameof(MenuCutCanRestore));
        OnPropertyChanged(nameof(MenuCutHasTransition));
        JoinSelectedCutCommand.NotifyCanExecuteChanged();
        RestoreAtSelectedCutCommand.NotifyCanExecuteChanged();
        return true;
    }

    /// <summary>Takes away the marker the menu was opened on.</summary>
    [RelayCommand]
    private void RemoveMenuMarker()
    {
        if (MenuMarker is { } marker)
        {
            RemoveMarker(marker);
            MenuMarker = null;
        }
    }

    /// <summary>Puts <paramref name="kind"/> on the selected cut (None takes its transition away).</summary>
    [RelayCommand]
    private void SetSelectedCutTransition(TransitionKind kind)
    {
        if (SelectedCut is { } cut)
        {
            SetTransitionAt(cut, kind);
        }
    }

    /// <summary>The two parts either side of the selected cut become one again.</summary>
    [RelayCommand(CanExecute = nameof(MenuCutCanJoin))]
    private void JoinSelectedCut()
    {
        if (SelectedCut is { } cut && !TrackOf(SequenceTrackKind.Video).IsLocked)
        {
            _editor.JoinAt(cut.JoinSourceMs);
        }
    }

    /// <summary>What was removed straight after the part before the selected cut comes back.</summary>
    [RelayCommand(CanExecute = nameof(MenuCutCanRestore))]
    private void RestoreAtSelectedCut()
    {
        if (SelectedCut is { } cut && !TrackOf(SequenceTrackKind.Video).IsLocked && _editor.Edits?.RemovedAfter(cut.Before) is { } removed)
        {
            _editor.OpenMenuAt(removed.StartMs + (removed.LengthMs / 2), 0);
            if (_editor.RestoreHereCommand.CanExecute(null))
            {
                _editor.RestoreHereCommand.Execute(null);
            }
        }
    }
}
