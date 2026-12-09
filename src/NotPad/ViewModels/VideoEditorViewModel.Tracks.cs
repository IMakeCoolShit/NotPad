using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Timeline;

namespace NotPad.ViewModels;

/// <summary>
/// The track headers' eye and mute, and the ruler's markers, as major editors have them. Hiding Text or Effects, or
/// muting the recording's sound, Music or Voice-over, is part of the edit: one undo step, listed in Changes with its ×,
/// and left out of the preview and the save alike (<see cref="OutputEdits"/>). Markers are named moments to come back
/// to: an undo step each, kept with the edit, never in Changes, since they change nothing that is saved.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string HIDE_TRACK_FORMAT = "Hide the {0} track";
    internal const string SHOW_TRACK_FORMAT = "Show the {0} track";
    internal const string MUTE_TRACK_FORMAT = "Mute the {0} track";
    internal const string UNMUTE_TRACK_FORMAT = "Unmute the {0} track";
    internal const string TRACK_HIDDEN_FORMAT = "{0} track hidden";
    internal const string TRACK_MUTED_FORMAT = "{0} track muted";
    internal const string LOCK_TRACK_FORMAT = "Lock the {0} track";
    internal const string UNLOCK_TRACK_FORMAT = "Unlock the {0} track";
    internal const string ADD_MARKER_TITLE = "Add marker";
    internal const string REMOVE_MARKER_TITLE = "Remove marker";
    internal const string MARKER_NAME_FORMAT = "Marker {0}";
    private const string TRACK_HIDDEN_DETAIL = "Left out of the preview and the saved video";
    private const string TRACK_MUTED_DETAIL = "Not heard in the preview or the saved video";
    private const string SHOW_TRACK_TIP = "Show this track again";
    private const string UNMUTE_TRACK_TIP = "Hear this track again";

    /// <summary>True while undo, redo or opening the edit sets the locks: that is not a step of its own.</summary>
    private bool _settingLocks;

    /// <summary>The edit's flag for the track <paramref name="kind"/>; V1 has none, as its picture can't be hidden.</summary>
    internal static SequenceTrack FlagOf(SequenceTrackKind kind) => kind switch
    {
        SequenceTrackKind.Text => SequenceTrack.Text,
        SequenceTrackKind.Effects => SequenceTrack.Effects,
        SequenceTrackKind.RecordingSound => SequenceTrack.RecordingSound,
        SequenceTrackKind.Music => SequenceTrack.Music,
        SequenceTrackKind.Voice => SequenceTrack.Voice,
        _ => SequenceTrack.None
    };

    /// <summary>
    /// Hides or shows (Text, Effects), or mutes or unmutes (the sound tracks), the track <paramref name="kind"/>, as one
    /// undo step; false when refused, or when it was already so.
    /// </summary>
    internal bool SetTrackSilenced(SequenceTrackKind kind, bool silenced)
    {
        var flag = FlagOf(kind);
        if (flag == SequenceTrack.None)
        {
            return false;
        }

        var name = TimelineTrackViewModel.NameOf(kind);
        var isSound = flag is SequenceTrack.RecordingSound or SequenceTrack.Music or SequenceTrack.Voice;
        var format = (isSound, silenced) switch
        {
            (true, true) => MUTE_TRACK_FORMAT,
            (true, false) => UNMUTE_TRACK_FORMAT,
            (false, true) => HIDE_TRACK_FORMAT,
            _ => SHOW_TRACK_FORMAT
        };
        return ApplyEdit(
            string.Format(CultureInfo.CurrentCulture, format, name),
            edits => edits.WithSilenced(silenced ? edits.Silenced | flag : edits.Silenced & ~flag));
    }

    /// <summary>True while the track <paramref name="kind"/> is locked on the timeline: nothing on it can be changed.</summary>
    internal bool IsTrackLocked(SequenceTrackKind kind) => Timeline.TrackOf(kind).IsLocked;

    /// <summary>The tracks locked on the timeline, kept with the edit so they open locked again.</summary>
    private List<SequenceTrackKind> LockedTracks() => [.. Timeline.Tracks.Where(track => track.IsLocked).Select(track => track.Kind)];

    /// <summary>
    /// <paramref name="track"/> was locked or unlocked: an undo step of its own, unless undo or redo did it or it was
    /// opened so, and kept with the edit, as the edit itself is.
    /// </summary>
    internal void OnTrackLockChanged(TimelineTrackViewModel track)
    {
        if (Edits is not { } edits || _disposed)
        {
            return;
        }

        if (!_settingLocks)
        {
            PushLockStep(string.Format(CultureInfo.CurrentCulture, track.IsLocked ? LOCK_TRACK_FORMAT : UNLOCK_TRACK_FORMAT, track.Name));
        }

        ScheduleKeep(edits);
    }

    /// <summary>Locks exactly the tracks in <paramref name="locked"/>, as undo, redo or opening the edit does: not a step itself.</summary>
    private void RestoreLocks(IReadOnlyCollection<SequenceTrackKind> locked)
    {
        _settingLocks = true;
        try
        {
            foreach (var track in Timeline.Tracks)
            {
                track.IsLocked = locked.Contains(track.Kind);
            }
        }
        finally
        {
            _settingLocks = false;
        }
    }

    /// <summary>True when the caption or effect <paramref name="id"/> is on a locked track, so the picture can't pick or move it.</summary>
    internal bool IsLookLocked(Guid id) =>
        (Captions.Any(caption => caption.Id == id) && IsTrackLocked(SequenceTrackKind.Text))
        || ((HiddenAreas.Any(area => area.Id == id) || Marks.Any(mark => mark.Id == id) || Zooms.Any(zoom => zoom.Id == id))
            && IsTrackLocked(SequenceTrackKind.Effects));

    /// <summary>M: a marker on the ruler where the playhead is, named "Marker n".</summary>
    [RelayCommand]
    private void AddMarker()
    {
        if (Edits is not { } edits || IsSaving)
        {
            return;
        }

        var at = (long)Math.Round(PositionMs);
        if (edits.Markers.Any(marker => marker.AtMs == at))
        {
            return;
        }

        // The next number no marker has: one taken off and another added never makes two of the same name.
        var number = edits.Markers.Count + 1;
        var name = string.Format(CultureInfo.CurrentCulture, MARKER_NAME_FORMAT, number);
        while (edits.Markers.Any(marker => marker.Name == name))
        {
            name = string.Format(CultureInfo.CurrentCulture, MARKER_NAME_FORMAT, ++number);
        }

        ApplyEdit(ADD_MARKER_TITLE, current => current.WithMarker(new TimelineMarker(Guid.NewGuid(), at, name)));
    }

    /// <summary>Takes the marker <paramref name="id"/> off the ruler, as one undo step.</summary>
    internal bool RemoveMarker(Guid id) => ApplyEdit(REMOVE_MARKER_TITLE, edits => edits.WithoutMarker(id));

    /// <summary>"Text track hidden", "Music track muted": one entry for each track hidden or muted.</summary>
    private static IEnumerable<EditorChange> ToTrackChanges(EditDecisionList edits)
    {
        foreach (var kind in Enum.GetValues<SequenceTrackKind>())
        {
            var flag = FlagOf(kind);
            if (flag == SequenceTrack.None || !edits.Silenced.HasFlag(flag))
            {
                continue;
            }

            var hidden = flag is SequenceTrack.Text or SequenceTrack.Effects;
            yield return new EditorChange(
                hidden ? EditorChangeKind.TrackHidden : EditorChangeKind.TrackMuted,
                0,
                edits.SourceDurationMs,
                string.Format(CultureInfo.CurrentCulture, hidden ? TRACK_HIDDEN_FORMAT : TRACK_MUTED_FORMAT, TimelineTrackViewModel.NameOf(kind)),
                hidden ? TRACK_HIDDEN_DETAIL : TRACK_MUTED_DETAIL,
                hidden ? SHOW_TRACK_TIP : UNMUTE_TRACK_TIP,
                Track: flag);
        }
    }

    /// <summary>Shows or unmutes the track again from Changes, or returns false when the change is not a track's.</summary>
    private bool RemoveTrackChange(EditorChange change)
    {
        if (change.Kind is not (EditorChangeKind.TrackHidden or EditorChangeKind.TrackMuted))
        {
            return false;
        }

        Apply(string.Format(CultureInfo.CurrentCulture, REMOVE_CHANGE_FORMAT, change.Title), edits => edits.WithSilenced(edits.Silenced & ~change.Track));
        return true;
    }
}
