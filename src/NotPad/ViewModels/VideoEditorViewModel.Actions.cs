using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// What makes the editor usable with the mouse alone: the toolbar's Split, Join and Restore working on what is at the
/// playhead, each saying in its tooltip why it is off; the getting-started guide shown until the first change (and
/// again from the help button); and the Changes panel, open on a roomy window and folded away on a narrow one.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    private const string SPLIT_TIP = "Split the recording in two at the playhead, so each side can be selected and removed (S)";
    private const string SPLIT_ALREADY_TIP = "The recording is already split at the playhead: move it to split somewhere else";
    private const string SPLIT_IN_CUT_TIP = "The playhead is on a removed part: move it onto a kept part to split there";
    private const string SPLIT_AT_EDGE_TIP = "Move the playhead into the recording to split it there";
    private const string NOT_OPEN_TIP = "Works once the recording has opened";
    private const string JOIN_TIP_FORMAT = "Join the two parts at {0} back into one";
    private const string NO_JOIN_TIP = "Nothing to join here: select a part next to a split, or put the playhead on the line between two parts";
    private const string RESTORE_TIP_FORMAT = "Bring back {0} ({1})";
    private const string NO_RESTORE_TIP = "Nothing to bring back here: put the playhead on a removed (faded) part, or remove the change in Changes";
    private const string MARK_IN_TIP = "Start a selection at the playhead (I)";
    private const string MARK_OUT_TIP = "End the selection at the playhead (O)";

    /// <summary>How close the playhead must be to a split for Join to act on it, as a share of the lanes' shown length.</summary>
    private const double JOIN_REACH_SHARE = 0.005;

    private bool _guideDismissed;
    private bool? _changesRoomy;
    private (long? Join, TimeRange? Restore, bool Split, (TimeRange Range, bool Unmute)? Mute) _actionsAtPlayhead;

    /// <summary>True when the Changes panel is showing; see <see cref="FitChangesToWidth"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowChangesPanel), nameof(HintText))]
    public partial bool IsChangesOpen { get; set; }

    /// <summary>The panel shows once there is a recording to change.</summary>
    public bool ShowChangesPanel => IsChangesOpen && HasRecording;

    /// <summary>True while the guide has been asked for again with the help button.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGuide))]
    public partial bool IsGuideRequested { get; set; }

    /// <summary>
    /// The getting-started guide over the picture: shown when the recording opens, until the first change or "Got it";
    /// the help button brings it back.
    /// </summary>
    /// <remarks>"Got it" is remembered for every editor from then on, and an edit carried on from last time never shows it.</remarks>
    public bool ShowGuide => HasRecording && !IsSaving && (IsGuideRequested || (!_guideDismissed && !_edits.IsGuideSeen && _history.Count <= 1));

    public string MarkInToolTip => HasRecording ? MARK_IN_TIP : NOT_OPEN_TIP;

    public string MarkOutToolTip => HasRecording ? MARK_OUT_TIP : NOT_OPEN_TIP;

    /// <summary>Split's tooltip, which says why it is off: on a removed part, already split there, or not open yet.</summary>
    public string SplitToolTip =>
        Edits is not { } edits ? NOT_OPEN_TIP
        : CanSplitAtPlayhead() ? SPLIT_TIP
        : edits.SplitPoints.Contains((long)PositionMs) ? SPLIT_ALREADY_TIP
        : IsInCut ? SPLIT_IN_CUT_TIP
        : SPLIT_AT_EDGE_TIP;

    public string JoinToolTip => JoinTarget() is { } splitMs
        ? string.Format(CultureInfo.CurrentCulture, JOIN_TIP_FORMAT, DurationConverter.FormatTenths(splitMs))
        : HasRecording ? NO_JOIN_TIP : NOT_OPEN_TIP;

    public string RestoreToolTip => RestoreTarget() is { } cut
        ? string.Format(CultureInfo.CurrentCulture, RESTORE_TIP_FORMAT, RestoredName(cut.StartMs, cut.EndMs), Range(cut.StartMs, cut.EndMs))
        : HasRecording ? NO_RESTORE_TIP : NOT_OPEN_TIP;

    /// <summary>
    /// True on a narrow window, where Delete part, Keep only, Join and Restore are under the Cut drop-down: the hints
    /// say where to find them.
    /// </summary>
    public bool IsNarrow => _changesRoomy == false;

    /// <summary>
    /// Follows the window's width: the panel opens on a roomy window and folds away on a narrow one. Only crossing from
    /// one to the other changes it, so the Changes button's choice holds while the window keeps its size class.
    /// </summary>
    public void FitChangesToWidth(bool roomy)
    {
        if (_changesRoomy == roomy)
        {
            return;
        }

        _changesRoomy = roomy;
        IsChangesOpen = roomy;
        OnPropertyChanged(nameof(IsNarrow));
        OnPropertyChanged(nameof(HintText));
    }

    /// <summary>The Changes button: shows the list of changes in the panel, or puts the panel away.</summary>
    [RelayCommand]
    private void ToggleChanges()
    {
        if (IsChangesShowing)
        {
            IsChangesOpen = false;
            return;
        }

        ShowChanges();
    }

    /// <summary>The removed-parts pill: opens the panel on Changes, where every change is listed.</summary>
    [RelayCommand]
    private void ShowChanges()
    {
        SelectedToolTab = EditorToolTab.Changes;
        IsChangesOpen = true;
    }

    /// <summary>The help button: shows the guide again, or puts it away.</summary>
    [RelayCommand]
    private void ToggleGuide()
    {
        if (ShowGuide)
        {
            DismissGuide();
            return;
        }

        IsGuideRequested = true;
    }

    [RelayCommand]
    private void DismissGuide()
    {
        _guideDismissed = true;
        _edits.RememberGuideSeen();
        IsGuideRequested = false;
        OnPropertyChanged(nameof(ShowGuide));
    }

    /// <summary>Joins the split at the playhead, or beside the selected part, back into one part.</summary>
    [RelayCommand(CanExecute = nameof(CanJoinAtPlayhead))]
    private void JoinAtPlayhead()
    {
        if (JoinTarget() is { } splitMs)
        {
            JoinAt(splitMs);
        }
    }

    /// <summary>Brings back the removed part under the playhead.</summary>
    [RelayCommand(CanExecute = nameof(CanRestoreAtPlayhead))]
    private void RestoreAtPlayhead()
    {
        if (RestoreTarget() is { } cut && Apply(DescribeRestore(cut.StartMs, cut.EndMs), edits => edits.Restore(cut.StartMs, cut.EndMs)))
        {
            ClearMarks();
        }
    }

    private bool CanJoinAtPlayhead() => !IsSaving && JoinTarget() != null;

    private bool CanRestoreAtPlayhead() => !IsSaving && RestoreTarget() != null;

    /// <summary>True when the playhead is strictly inside a kept part and not already on a split.</summary>
    private bool CanSplitAtPlayhead()
    {
        if (IsSaving || Edits is not { } edits)
        {
            return false;
        }

        var ms = (long)PositionMs;
        return edits.Kept.Any(range => ms > range.StartMs && ms < range.EndMs) && !edits.SplitPoints.Contains(ms);
    }

    /// <summary>
    /// What Join acts on: the split under the playhead (within a hair, at this zoom), else the split beside the selected
    /// part, the one after it first.
    /// </summary>
    private long? JoinTarget()
    {
        if (Edits is not { } edits || edits.SplitPoints.Count == 0)
        {
            return null;
        }

        var reach = Math.Max(1, (long)(Viewport.LengthMs * JOIN_REACH_SHARE));
        if (edits.SplitPointNear((long)PositionMs, reach) is { } near)
        {
            return near;
        }

        if (!HasSelection)
        {
            return null;
        }

        var (start, end) = (SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs);
        return edits.SplitPoints.Contains(end) ? end
            : edits.SplitPoints.Contains(start) ? start
            : null;
    }

    /// <summary>The removed part under the playhead, which Restore brings back; null on a kept part.</summary>
    private TimeRange? RestoreTarget()
    {
        if (Edits is not { } edits)
        {
            return null;
        }

        var ms = (long)PositionMs;
        var cut = edits.Removed.FirstOrDefault(range => range.Contains(ms) || (ms >= edits.SourceDurationMs && range.EndMs >= edits.SourceDurationMs));
        return cut.LengthMs > 0 ? cut : null;
    }

    /// <summary>
    /// Re-checks Split, Join, Restore and Mute part after the playhead, the marks or the edit moved; says so only when what they act
    /// on changed (or <paramref name="always"/>), so playing does not re-evaluate the toolbar on every frame.
    /// </summary>
    private void RefreshActionsAtPlayhead(bool always = false)
    {
        var now = (JoinTarget(), RestoreTarget(), CanSplitAtPlayhead(), MutePartTarget());
        if (!always && now == _actionsAtPlayhead)
        {
            return;
        }

        var splitChanged = always || now.Item3 != _actionsAtPlayhead.Split;
        _actionsAtPlayhead = now;
        OnPropertyChanged(nameof(JoinToolTip));
        OnPropertyChanged(nameof(RestoreToolTip));
        OnPropertyChanged(nameof(SplitToolTip));
        OnPropertyChanged(nameof(MutePartText));
        OnPropertyChanged(nameof(MutePartToolTip));
        JoinAtPlayheadCommand.NotifyCanExecuteChanged();
        RestoreAtPlayheadCommand.NotifyCanExecuteChanged();
        MutePartCommand.NotifyCanExecuteChanged();
        if (splitChanged)
        {
            SplitAtPlayheadCommand.NotifyCanExecuteChanged();
        }
    }
}
