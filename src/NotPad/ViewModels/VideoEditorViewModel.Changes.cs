using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// The Changes panel: every change in effect now, in timeline order, worked out from the edit itself rather than from
/// what was done when. Each can be jumped to, or removed on its own whatever order the changes were made in; a removed
/// change simply leaves the list. Undo still brings a removal back, as it does any edit.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string NO_CHANGES_TEXT = "No changes yet";
    internal const string TRIMMED_START_TITLE = "Trimmed start";
    internal const string TRIMMED_END_TITLE = "Trimmed end";
    internal const string MUTED_TITLE = "Muted";
    internal const string SPLIT_TITLE = "Split";
    private const string CHANGE_DETAIL_FORMAT = "{0} · {1}";

    /// <summary>Said of a change whose whole stretch has been cut: it is kept, but nothing of it is in the result.</summary>
    internal const string IN_REMOVED_PART_SUFFIX = " · in a removed part";
    private const string SPLIT_DETAIL_FORMAT = "at {0}";
    private const string REMOVE_TRIM_TIP = "Bring the trimmed part back";
    private const string REMOVE_CUT_TIP = "Bring this part back";
    private const string REMOVE_MUTE_TIP = "Turn the sound back on here";
    private const string REMOVE_SPLIT_TIP = "Join the two parts back into one";
    private const string REMOVE_CHANGE_FORMAT = "Remove {0}";
    private const string ONE_CHANGE_TEXT = "1 change";
    private const string CHANGES_COUNT_FORMAT = "{0} changes";
    private const string REMOVE_ALL_TIP = "Go back to the recording as it was when you opened it. Undo brings everything back.";
    private const string NOTHING_TO_REMOVE_TIP = "There are no changes to remove";
    private const string REMOVE_ALL_TITLE = "Remove all changes?";
    private const string REMOVE_ALL_MESSAGE =
        "Everything you removed comes back, muted sound plays again, the parts are joined and the picture goes back to how it was. "
        + "Undo brings your changes back.";

    private const string REMOVE_ALL_CONFIRM = "Remove all";
    private const string REMOVE_ALL_CANCEL = "Keep my changes";

    private IReadOnlyList<EditorChange> _changes = [];

    /// <summary>The changes in effect, in timeline order: trims, cuts, muted stretches, splits and the picture's changes.</summary>
    public IReadOnlyList<EditorChange> Changes => _changes;

    public bool HasAnyChanges => Changes.Count > 0;

    /// <summary>"3 changes", beside the panel's title; empty with none.</summary>
    public string ChangesCountText => Changes.Count switch
    {
        0 => string.Empty,
        1 => ONE_CHANGE_TEXT,
        var count => string.Format(CultureInfo.CurrentCulture, CHANGES_COUNT_FORMAT, count)
    };

    /// <summary>True when there is something to remove: the edit differs from the recording as opened.</summary>
    public bool CanRemoveAllChanges => !IsSaving && HasAnyChanges;

    public string RemoveAllChangesToolTip => CanRemoveAllChanges ? REMOVE_ALL_TIP : NOTHING_TO_REMOVE_TIP;

    /// <summary>A click on a change: the playhead goes to it, and the lanes show it.</summary>
    [RelayCommand]
    private void JumpToChange(EditorChange? change)
    {
        if (change == null || Edits is not { } edits)
        {
            return;
        }

        if (change.LookId is { } lookId && LookShown(edits.Looks, lookId) is { } shown)
        {
            JumpToLook(edits, change, shown);
            return;
        }

        // A hidden area or caption already showing at the playhead stays where it is: the picture shows it selected.
        var showing = change.LookId != null && PositionMs >= change.StartMs && PositionMs < change.EndMs;
        if (change.Kind is not (EditorChangeKind.Crop or EditorChangeKind.NoiseReduced or EditorChangeKind.VolumeEvened or EditorChangeKind.TrackHidden
            or EditorChangeKind.TrackMuted) && !showing)
        {
            // A change whose start was cut away is gone to where it first shows in the result, not into the cut.
            var firstKept = edits.NextKeptMs(change.StartMs);
            JumpTo(firstKept is { } kept && kept < Math.Max(change.EndMs, change.StartMs + 1) ? kept : change.StartMs);
        }

        // The timeline shows the result: zoomed in, it scrolls to where the change plays.
        var viewport = Timeline.Viewport;
        if (change.EndMs > change.StartMs && viewport.IsZoomed
            && edits.InResult(new TimeRange(change.StartMs, Math.Min(edits.SourceDurationMs, change.EndMs))) is { Count: > 0 } played)
        {
            var (start, end) = (played[0].StartMs, played[^1].EndMs);
            if (start < viewport.StartMs || end > viewport.EndMs)
            {
                viewport.ShowRange(start, end);
            }
        }

        FocusPictureChange(change);
    }

    /// <summary>
    /// The change's × : takes back that change only. A cut or trim is brought back, a muted stretch plays again, a split
    /// is joined; the others stay as they are.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanRemoveChange))]
    private void RemoveChange(EditorChange? change)
    {
        if (change == null || IsSaving || RemoveClipChange(change) || RemovePictureChange(change) || RemoveSpeedOrSoundChange(change) || RemoveVolumeChange(change) || RemoveTransitionChange(change)
            || RemoveOrderChange(change) || RemoveMusicChange(change) || RemoveVoiceChange(change) || RemoveTrackChange(change))
        {
            return;
        }

        var title = string.Format(CultureInfo.CurrentCulture, REMOVE_CHANGE_FORMAT, change.Title);
        Func<EditDecisionList, EditDecisionList> operation = change.Kind switch
        {
            EditorChangeKind.Muted => edits => edits.Unmute(change.StartMs, change.EndMs),
            EditorChangeKind.Split => edits => edits.Join(change.StartMs),
            _ => edits => edits.Restore(change.StartMs, change.EndMs)
        };
        if (Apply(title, operation))
        {
            ClearMarks();
        }
    }

    /// <summary>Back to the recording as it was opened, after asking; Undo still brings the changes back.</summary>
    [RelayCommand(CanExecute = nameof(CanRemoveAllChanges))]
    private async Task RemoveAllChangesAsync()
    {
        if (!CanRemoveAllChanges
            || !await Dialogs.ConfirmAsync(REMOVE_ALL_TITLE, REMOVE_ALL_MESSAGE, REMOVE_ALL_CONFIRM, REMOVE_ALL_CANCEL, destructive: true)
            || !CanRemoveAllChanges
            || Edits is not { } current)
        {
            return;
        }

        // Markers are not changes: they stay, on the moments they were on.
        if (Apply(REMOVED_ALL_TITLE, _ => current.Markers.Aggregate(EditDecisionList.Whole(current.RecordingDurationMs), (edits, marker) => edits.WithMarker(marker))))
        {
            ClearMarks();
        }
    }

    private bool CanRemoveChange(EditorChange? change) => !IsSaving && change != null;

    /// <summary>
    /// A click on a caption's or effect's change: the playhead goes to its start on the timeline, unless it is already
    /// over it (the picture shows it selected); the timeline scrolls to it.
    /// </summary>
    private void JumpToLook(EditDecisionList edits, EditorChange change, TimeRange shown)
    {
        var played = change.Kind == EditorChangeKind.Text ? edits.TextInResult(shown) : edits.EffectInResult(shown);
        if (played is { } stretch && !stretch.Contains(PlayheadResultMs))
        {
            SeekToResult(stretch.StartMs);
        }

        var viewport = Timeline.Viewport;
        if (played is { } visible && viewport.IsZoomed && (visible.StartMs < viewport.StartMs || visible.EndMs > viewport.EndMs))
        {
            viewport.ShowRange(visible.StartMs, visible.EndMs);
        }

        FocusPictureChange(change);
    }

    private void RaiseChangesChanged()
    {
        _changes = Edits is { } edits ? ToChanges(edits, _pictureSize) : [];
        OnPropertyChanged(nameof(Changes));
        OnPropertyChanged(nameof(HasAnyChanges));
        OnPropertyChanged(nameof(ChangesCountText));
        OnPropertyChanged(nameof(CanRemoveAllChanges));
        OnPropertyChanged(nameof(RemoveAllChangesToolTip));
        RemoveAllChangesCommand.NotifyCanExecuteChanged();
        RemoveChangeCommand.NotifyCanExecuteChanged();
    }

    /// <summary>The edit's changes as the panel lists them, in the order they fall on the timeline.</summary>
    private static List<EditorChange> ToChanges(EditDecisionList edits, (int Width, int Height) pictureSize)
    {
        List<EditorChange> changes = [];
        foreach (var cut in ToCuts(edits, edits.Removed, edits.SourceDurationMs))
        {
            var kind = cut.StartMs <= 0 ? EditorChangeKind.TrimmedStart
                : cut.EndMs >= edits.SourceDurationMs ? EditorChangeKind.TrimmedEnd
                : EditorChangeKind.Cut;
            var title = kind switch
            {
                EditorChangeKind.TrimmedStart => TRIMMED_START_TITLE,
                EditorChangeKind.TrimmedEnd => TRIMMED_END_TITLE,
                _ => cut.KindText
            };
            changes.Add(new EditorChange(
                kind, cut.StartMs, cut.EndMs, title, Detail(edits, cut.StartMs, cut.EndMs), kind == EditorChangeKind.Cut ? REMOVE_CUT_TIP : REMOVE_TRIM_TIP));
        }

        foreach (var muted in edits.Muted)
        {
            changes.Add(new EditorChange(
                EditorChangeKind.Muted, muted.StartMs, muted.EndMs, MUTED_TITLE, Detail(edits, muted.StartMs, muted.EndMs) + RemovedSuffix(edits, muted), REMOVE_MUTE_TIP));
        }

        foreach (var split in edits.SplitPoints.Where(split => !IsClipStart(edits, split)))
        {
            changes.Add(new EditorChange(
                EditorChangeKind.Split,
                split,
                split,
                SPLIT_TITLE,
                string.Format(CultureInfo.CurrentCulture, SPLIT_DETAIL_FORMAT, TimelineTime(edits, split)),
                REMOVE_SPLIT_TIP));
        }

        changes.AddRange(ToPictureChanges(edits, pictureSize));
        changes.AddRange(ToSpeedAndSoundChanges(edits));
        changes.AddRange(ToVolumeChanges(edits));
        changes.AddRange(ToTransitionChanges(edits));
        changes.AddRange(ToOrderChanges(edits));
        changes.AddRange(ToMusicChanges(edits));
        changes.AddRange(ToVoiceChanges(edits));
        changes.AddRange(ToClipChanges(edits));
        changes.AddRange(ToAimChanges(edits));
        changes.AddRange(ToTrackChanges(edits));
        return [.. changes.OrderBy(change => change.StartMs).ThenBy(change => change.Kind)];
    }

    /// <summary><see cref="IN_REMOVED_PART_SUFFIX"/> when none of <paramref name="range"/> is in the result, else nothing.</summary>
    private static string RemovedSuffix(EditDecisionList edits, TimeRange range) =>
        range.LengthMs > 0 && edits.InResult(range).Count == 0 ? IN_REMOVED_PART_SUFFIX : string.Empty;

    /// <summary>How long <paramref name="range"/> lasts in the result: its kept share, the sped-up parts counting for less.</summary>
    private static long ResultLengthOf(EditDecisionList edits, TimeRange range) => edits.InResult(range).Sum(shown => shown.LengthMs);

    private static string Detail(EditDecisionList edits, long startMs, long endMs) =>
        string.Format(CultureInfo.CurrentCulture, CHANGE_DETAIL_FORMAT, Range(edits, startMs, endMs), FormatLength(endMs - startMs));
}
