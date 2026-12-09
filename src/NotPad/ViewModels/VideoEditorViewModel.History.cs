using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// Undo and redo: a plain safety net over every edit. The steps are kept, with a name each for the buttons' tooltips,
/// but never listed: what the editor shows is the Changes panel, the edit as it stands now.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    /// <summary>Most steps kept; past it the oldest after the opened recording goes, so the stack never grows without end.</summary>
    internal const int MAX_HISTORY = 500;

    internal const string OPENED_TITLE = "Opened recording";
    internal const string REMOVED_ALL_TITLE = "Remove all changes";
    private const string CUT_FORMAT = "Cut {0}";
    private const string DELETED_PART_FORMAT = "Delete part {0}";
    private const string KEPT_ONLY_FORMAT = "Keep only {0}";
    private const string TRIMMED_START_FORMAT = "Trim start to {0}";
    private const string TRIMMED_END_FORMAT = "Trim end to {0}";
    private const string TRIMMED_BOTH_FORMAT = "Trim to {0}";
    private const string SPLIT_FORMAT = "Split at {0}";
    private const string JOINED_FORMAT = "Join parts at {0}";
    private const string RESTORED_FORMAT = "Bring back {0}";
    private const string AT_CUT_FORMAT = "at {0}";
    private const string RESTORED_START_TEXT = "the trimmed start";
    private const string RESTORED_END_TEXT = "the trimmed end";
    private const string UNDO_FORMAT = "Undo “{0}” (Ctrl+Z)";
    private const string REDO_FORMAT = "Redo “{0}” (Ctrl+Y)";
    private const string NOTHING_TO_UNDO_TIP = "Nothing to undo yet";
    private const string NOTHING_TO_REDO_TIP = "Nothing to redo";
    private const string UNDONE_FORMAT = "Undone: {0}";
    private const string REDONE_FORMAT = "Redone: {0}";

    private readonly List<EditorHistoryEntry> _history = [];
    private int _historyIndex = -1;

    /// <summary>Off while saving: the edit being written must not change under the save.</summary>
    public bool CanUndo => _historyIndex > 0 && !IsSaving;

    public bool CanRedo => _historyIndex < _history.Count - 1 && !IsSaving;

    /// <summary>"Undo “Cut 0:12.0 – 0:19.0” (Ctrl+Z)": what undo would take back, or that there is nothing.</summary>
    public string UndoToolTip => _historyIndex > 0
        ? string.Format(CultureInfo.CurrentCulture, UNDO_FORMAT, _history[_historyIndex].Title)
        : NOTHING_TO_UNDO_TIP;

    /// <summary>What redo would bring back, or that there is nothing.</summary>
    public string RedoToolTip => _historyIndex >= 0 && _historyIndex < _history.Count - 1
        ? string.Format(CultureInfo.CurrentCulture, REDO_FORMAT, _history[_historyIndex + 1].Title)
        : NOTHING_TO_REDO_TIP;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo()
    {
        var undone = _history[_historyIndex].Title;
        if (GoToStep(_historyIndex - 1))
        {
            ShowToast(string.Format(CultureInfo.CurrentCulture, UNDONE_FORMAT, undone));
        }
    }

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo()
    {
        if (GoToStep(_historyIndex + 1))
        {
            ShowToast(string.Format(CultureInfo.CurrentCulture, REDONE_FORMAT, _history[_historyIndex].Title));
        }
    }

    /// <summary>Starts the stack afresh at the recording as opened.</summary>
    private void StartHistory(EditDecisionList opened)
    {
        _history.Clear();
        _history.Add(new EditorHistoryEntry(OPENED_TITLE, opened, LockedTracks()));
        _historyIndex = 0;
        Edits = opened;
        RaiseHistoryChanged();
    }

    /// <summary>Moves the edit to step <paramref name="index"/>; false when refused while saving or out of range.</summary>
    private bool GoToStep(int index)
    {
        if (IsSaving || index < 0 || index >= _history.Count || index == _historyIndex)
        {
            return false;
        }

        _historyIndex = index;
        Edits = _history[index].Edits;
        RestoreLocks(_history[index].Locked);
        ErrorText = string.Empty;
        RaiseHistoryChanged();
        return true;
    }

    /// <summary>A track just locked or unlocked, as a step of its own named <paramref name="title"/>: the edit stays as it is.</summary>
    private void PushLockStep(string title)
    {
        if (Edits is not { } edits || _historyIndex < 0)
        {
            return;
        }

        Push(new EditorHistoryEntry(title, edits, LockedTracks()));
        RaiseHistoryChanged();
        ShowToast(title);
    }

    /// <summary>Drops the steps that had been undone, adds <paramref name="entry"/> as the step now, and keeps the stack bounded.</summary>
    private void Push(EditorHistoryEntry entry, bool mergeWithLast = false)
    {
        _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        if (mergeWithLast && _historyIndex > 0 && _history[_historyIndex].Title == entry.Title)
        {
            _history.RemoveAt(_historyIndex);
        }

        _history.Add(entry);
        if (_history.Count > MAX_HISTORY)
        {
            _history.RemoveAt(1);
        }

        _historyIndex = _history.Count - 1;
    }

    /// <summary>
    /// Runs one edit as an undoable step named <paramref name="title"/>; false when it was refused (its reason is in
    /// <see cref="ErrorText"/>) or changed nothing. Steps that had been undone are dropped: redo has nothing left.
    /// </summary>
    /// <remarks>
    /// With <paramref name="mergeWithLast"/>, a step straight after one of the same name replaces it, so a slider
    /// dragged through many values is one undo step. Without <paramref name="toast"/> the step is not named over the
    /// picture: for an edit that is itself seen on the picture as it is made.
    /// </remarks>
    private bool Apply(string title, Func<EditDecisionList, EditDecisionList> operation, bool mergeWithLast = false, bool toast = true)
    {
        if (Edits == null || _historyIndex < 0)
        {
            return false;
        }

        EditDecisionList next;
        try
        {
            next = operation(Edits);
        }
        catch (RecordingEditException exception)
        {
            ErrorText = exception.Message;
            return false;
        }

        // A cut or trim inside a part already cut changes nothing, and must not leave a step that does nothing.
        if (next.IsSameEdit(Edits))
        {
            return false;
        }

        Push(new EditorHistoryEntry(title, next, LockedTracks()), mergeWithLast);
        Edits = next;
        ErrorText = string.Empty;
        _guideDismissed = true;
        IsGuideRequested = false;
        RaiseHistoryChanged();

        // Every edit says what it did, briefly, over the picture: a change made with a drag or a key is seen to land.
        if (toast)
        {
            ShowToast(title);
        }

        return true;
    }

    private void RaiseHistoryChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(UndoToolTip));
        OnPropertyChanged(nameof(RedoToolTip));
        OnPropertyChanged(nameof(ShowGuide));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        RaiseChangesChanged();
    }

    /// <summary>
    /// "0:01.0 – 0:02.5": where <paramref name="startMs"/> to <paramref name="endMs"/> of the recording sit on the
    /// timeline, as the ruler reads, so a toast or a row in Changes matches what is seen; a stretch cut away is "at" the
    /// cut it left. Without an edit, the recording's own times.
    /// </summary>
    private static string Range(EditDecisionList? edits, long startMs, long endMs)
    {
        var (start, end) = (Math.Min(startMs, endMs), Math.Max(startMs, endMs));
        if (edits == null)
        {
            return DurationConverter.FormatTenths(start) + RANGE_SEPARATOR + DurationConverter.FormatTenths(end);
        }

        if (end > start && edits.InResult(new TimeRange(start, end)) is { Count: > 0 } shown)
        {
            return DurationConverter.FormatTenths(shown[0].StartMs) + RANGE_SEPARATOR + DurationConverter.FormatTenths(shown[^1].EndMs);
        }

        return string.Format(CultureInfo.CurrentCulture, AT_CUT_FORMAT, TimelineTime(edits, start));
    }

    /// <summary>Where <paramref name="sourceMs"/> of the recording sits on the timeline, as the ruler reads it; a moment cut away, at its cut.</summary>
    private static string TimelineTime(EditDecisionList? edits, long sourceMs) =>
        DurationConverter.FormatTenths(edits?.ToResultMsAtCut(sourceMs) ?? sourceMs);

    /// <summary><paramref name="format"/> with where <paramref name="sourceMs"/> sits on the timeline before the edit is made.</summary>
    private string At(string format, long sourceMs) =>
        string.Format(CultureInfo.CurrentCulture, format, TimelineTime(Edits, sourceMs));

    /// <summary><paramref name="format"/> with a moment already in timeline time, as a gesture on the timeline gives it.</summary>
    private static string AtResult(string format, long resultMs) =>
        string.Format(CultureInfo.CurrentCulture, format, DurationConverter.FormatTenths(resultMs));

    /// <summary>"Delete part …" when exactly one of the parts is removed, "Cut …" for any other stretch.</summary>
    private string DescribeRemoval(long startMs, long endMs) =>
        Edits is { Segments.Count: > 1 } edits && edits.Segments.Contains(new TimeRange(startMs, endMs))
            ? string.Format(CultureInfo.CurrentCulture, DELETED_PART_FORMAT, Range(Edits, startMs, endMs))
            : string.Format(CultureInfo.CurrentCulture, CUT_FORMAT, Range(Edits, startMs, endMs));

    private string DescribeKeep(long startMs, long endMs) =>
        string.Format(CultureInfo.CurrentCulture, KEPT_ONLY_FORMAT, Range(Edits, startMs, endMs));

    /// <summary>"Trim start to 0:02.5", "Trim end to …", or both ends at once, from where the ends were.</summary>
    private string DescribeTrim(long startMs, long endMs)
    {
        var (start, end) = (Math.Min(startMs, endMs), Math.Max(startMs, endMs));
        if (Edits is not { } edits)
        {
            return string.Format(CultureInfo.CurrentCulture, TRIMMED_BOTH_FORMAT, Range(Edits, start, end));
        }

        var startMoved = start != edits.Kept[0].StartMs;
        var endMoved = end != edits.Kept[^1].EndMs;
        return startMoved && !endMoved ? At(TRIMMED_START_FORMAT, start)
            : endMoved && !startMoved ? At(TRIMMED_END_FORMAT, end)
            : string.Format(CultureInfo.CurrentCulture, TRIMMED_BOTH_FORMAT, Range(Edits, start, end));
    }

    /// <summary>"Bring back Cut 2", or "Bring back the trimmed start" / "end".</summary>
    private string DescribeRestore(long startMs, long endMs) =>
        string.Format(CultureInfo.CurrentCulture, RESTORED_FORMAT, RestoredName(startMs, endMs));

    /// <summary>A removed part's name, as the Changes panel gives it: "Cut 2", "the trimmed start" or "the trimmed end".</summary>
    private string RestoredName(long startMs, long endMs) =>
        startMs <= 0 ? RESTORED_START_TEXT
        : endMs >= (Edits?.SourceDurationMs ?? 0) ? RESTORED_END_TEXT
        : Cuts.FirstOrDefault(cut => cut.StartMs == startMs)?.KindText ?? Range(Edits, startMs, endMs);
}
