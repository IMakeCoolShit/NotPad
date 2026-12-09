using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// The lanes' right-click menu: the edits that make sense at the moment clicked (split there, delete or keep the part
/// under it, mark there, join a split, bring a cut back) and zooming to the selection. Each is one undo step, as the
/// toolbar's are. A split point is also joined straight from the timeline, from the × over it.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    private const string DELETE_PART_TEXT = "Delete this part";
    private const string DELETE_SELECTION_TEXT = "Delete the selection";
    private const string KEEP_PART_TEXT = "Keep only this part";
    private const string KEEP_SELECTION_TEXT = "Keep only the selection";

    /// <summary>Space left either side of the selection when zooming to it, as a share of its length.</summary>
    private const double ZOOM_TO_SELECTION_MARGIN = 0.1;

    /// <summary>The moment the lane menu was opened over, in source milliseconds; null until it first opens.</summary>
    public long? MenuMs { get; private set; }

    /// <summary>The split point the menu was opened on or beside, which "Join" removes; null when there is none.</summary>
    public long? MenuSplitMs { get; private set; }

    /// <summary>True when the menu was opened on a split point, so it offers to join the parts either side.</summary>
    public bool MenuOnSplit => MenuSplitMs.HasValue;

    /// <summary>True when the menu was opened over a removed part, so it offers to bring it back.</summary>
    public bool MenuOnCut => MenuCut() != null;

    /// <summary>"Delete the selection" when the menu was opened inside it, otherwise "Delete this part".</summary>
    public string DeleteHereText => MenuSelectionHit() ? DELETE_SELECTION_TEXT : DELETE_PART_TEXT;

    /// <summary>"Keep only the selection" when the menu was opened inside it, otherwise "Keep only this part".</summary>
    public string KeepHereText => MenuSelectionHit() ? KEEP_SELECTION_TEXT : KEEP_PART_TEXT;

    /// <summary>
    /// Called as the lane menu opens over <paramref name="sourceMs"/>: what it offers depends on what is there. A split
    /// point within <paramref name="reachMs"/> (the pointer's slop, in time) can be joined.
    /// </summary>
    public void OpenMenuAt(long sourceMs, long reachMs)
    {
        MenuMs = Math.Clamp(sourceMs, 0, (long)DurationMs);
        MenuSplitMs = Edits?.SplitPointNear(MenuMs.Value, Math.Max(0, reachMs));

        // Raised every time, not only on a change: the same moment can mean something else after an edit.
        OnPropertyChanged(nameof(MenuMs));
        OnPropertyChanged(nameof(MenuSplitMs));
        OnPropertyChanged(nameof(MenuOnSplit));
        OnPropertyChanged(nameof(MenuOnCut));
        OnPropertyChanged(nameof(MenuOnMuted));
        OnPropertyChanged(nameof(MenuOffersMute));
        OnPropertyChanged(nameof(MenuOnSpedUp));
        OnPropertyChanged(nameof(DeleteHereText));
        OnPropertyChanged(nameof(KeepHereText));
        SplitHereCommand.NotifyCanExecuteChanged();
        DeleteHereCommand.NotifyCanExecuteChanged();
        KeepHereCommand.NotifyCanExecuteChanged();
        MarkInHereCommand.NotifyCanExecuteChanged();
        MarkOutHereCommand.NotifyCanExecuteChanged();
        JoinHereCommand.NotifyCanExecuteChanged();
        RestoreHereCommand.NotifyCanExecuteChanged();
        ZoomToSelectionCommand.NotifyCanExecuteChanged();
        MuteHereCommand.NotifyCanExecuteChanged();
        UnmuteHereCommand.NotifyCanExecuteChanged();
        NormalSpeedHereCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Joins the two parts either side of the split point at <paramref name="splitMs"/> back into one: one undo step.</summary>
    public void JoinAt(long splitMs)
    {
        if (!IsSaving)
        {
            Apply(At(JOINED_FORMAT, splitMs), edits => edits.Join(splitMs));
        }
    }

    [RelayCommand(CanExecute = nameof(CanSplitHere))]
    private void SplitHere() => Apply(At(SPLIT_FORMAT, MenuMs!.Value), edits => edits.Split(MenuMs!.Value));

    /// <summary>Removes the selection, if the menu was opened inside it, or else the part under the pointer.</summary>
    [RelayCommand(CanExecute = nameof(CanEditPartHere))]
    private void DeleteHere()
    {
        if (MenuPart() is not { } part)
        {
            return;
        }

        var title = DescribeRemoval(part.StartMs, part.EndMs);
        if (Apply(title, edits => edits.Cut(part.StartMs, part.EndMs)))
        {
            ClearMarks();
        }
    }

    /// <summary>Keeps only the selection, if the menu was opened inside it, or else the part under the pointer.</summary>
    [RelayCommand(CanExecute = nameof(CanEditPartHere))]
    private void KeepHere()
    {
        if (MenuPart() is { } part && Apply(DescribeKeep(part.StartMs, part.EndMs), edits => edits.Trim(part.StartMs, part.EndMs)))
        {
            ClearMarks();
        }
    }

    /// <summary>Moves the playhead to where the menu was opened and starts the selection there, as I does.</summary>
    [RelayCommand(CanExecute = nameof(CanMarkHere))]
    private void MarkInHere()
    {
        JumpTo(MenuMs!.Value);
        MarkIn();
    }

    /// <summary>Moves the playhead to where the menu was opened and ends the selection there, as O does.</summary>
    [RelayCommand(CanExecute = nameof(CanMarkHere))]
    private void MarkOutHere()
    {
        JumpTo(MenuMs!.Value);
        MarkOut();
    }

    [RelayCommand(CanExecute = nameof(CanJoinHere))]
    private void JoinHere() => JoinAt(MenuSplitMs!.Value);

    /// <summary>Brings back the removed part the menu was opened over.</summary>
    [RelayCommand(CanExecute = nameof(CanRestoreHere))]
    private void RestoreHere()
    {
        if (MenuCut() is { } cut)
        {
            Apply(DescribeRestore(cut.StartMs, cut.EndMs), edits => edits.Restore(cut.StartMs, cut.EndMs));
        }
    }

    /// <summary>Z: fills the lanes with the selection, a little room either side.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ZoomToSelection()
    {
        var selection = SelectionRange!.Value;
        var margin = selection.LengthMs * ZOOM_TO_SELECTION_MARGIN;
        Viewport.ShowRange(selection.StartMs - margin, selection.EndMs + margin);

        // The timeline shows the result: it zooms to where the selection plays in it.
        if (Edits?.InResult(selection) is { Count: > 0 } played)
        {
            var start = played.Min(range => range.StartMs);
            var end = played.Max(range => range.EndMs);
            var resultMargin = (end - start) * ZOOM_TO_SELECTION_MARGIN;
            Timeline.Viewport.ShowRange(start - resultMargin, end + resultMargin);
        }
    }

    private bool CanSplitHere() =>
        !IsSaving && Edits is { } edits && MenuMs is { } ms
        && edits.Kept.Any(range => ms > range.StartMs && ms < range.EndMs) && !edits.SplitPoints.Contains(ms);

    private bool CanEditPartHere() => !IsSaving && MenuPart() != null;

    private bool CanMarkHere() => !IsSaving && HasRecording && MenuMs.HasValue;

    private bool CanJoinHere() => !IsSaving && MenuSplitMs.HasValue;

    private bool CanRestoreHere() => !IsSaving && MenuCut() != null;

    private bool MenuSelectionHit() =>
        HasSelection && MenuMs is { } ms && ms >= SelectionRange!.Value.StartMs && ms < SelectionRange!.Value.EndMs;

    /// <summary>
    /// What Delete and Keep act on: the selection when the menu was opened inside it; else the part under the pointer,
    /// once the recording is in more than one part (the only part is the whole result, which neither can act on).
    /// </summary>
    private TimeRange? MenuPart()
    {
        if (MenuSelectionHit())
        {
            return new TimeRange(SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs);
        }

        if (Edits is not { Segments.Count: > 1 } edits || MenuMs is not { } ms)
        {
            return null;
        }

        var part = edits.Segments.FirstOrDefault(range => range.Contains(ms));
        return part.LengthMs > 0 ? part : null;
    }

    /// <summary>The removed part the menu was opened over, or null over a kept part.</summary>
    private TimeRange? MenuCut()
    {
        if (Edits is not { } edits || MenuMs is not { } ms)
        {
            return null;
        }

        var cut = edits.Removed.FirstOrDefault(range => range.Contains(ms));
        return cut.LengthMs > 0 ? cut : null;
    }
}
