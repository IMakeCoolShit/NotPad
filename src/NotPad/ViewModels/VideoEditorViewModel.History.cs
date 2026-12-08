using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// The editor's history, as Photoshop has it: every step in plain words, from "Opened recording" on. It is the undo
/// stack itself, a list and a place in it: undo and redo move one step, a click on an entry moves straight to it, and
/// the steps after the current one stay, greyed, until a new change replaces them.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    /// <summary>Most steps kept; past it the oldest after "Opened recording" goes, so the list never grows without end.</summary>
    internal const int MAX_HISTORY = 500;

    internal const string OPENED_TITLE = "Opened recording";
    internal const string STARTED_OVER_TITLE = "Started over";
    private const string CUT_FORMAT = "Cut {0}";
    private const string DELETED_PART_FORMAT = "Deleted part {0}";
    private const string KEPT_ONLY_FORMAT = "Kept only {0}";
    private const string TRIMMED_START_FORMAT = "Trimmed start to {0}";
    private const string TRIMMED_END_FORMAT = "Trimmed end to {0}";
    private const string TRIMMED_BOTH_FORMAT = "Trimmed to {0}";
    private const string SPLIT_FORMAT = "Split at {0}";
    private const string JOINED_FORMAT = "Joined parts at {0}";
    private const string RESTORED_FORMAT = "Restored {0}";
    private const string RESTORED_START_TEXT = "the trimmed start";
    private const string RESTORED_END_TEXT = "the trimmed end";
    private const string ENTRY_RESULT_FORMAT = "Result {0}";
    private const string UNDO_FORMAT = "Undo “{0}” (Ctrl+Z)";
    private const string REDO_FORMAT = "Redo “{0}” (Ctrl+Y)";
    private const string NOTHING_TO_UNDO_TIP = "Nothing to undo yet";
    private const string NOTHING_TO_REDO_TIP = "Nothing to redo";
    private const string START_OVER_TIP = "Go back to the recording as it was when you opened it. You can undo this.";
    private const string NOTHING_TO_START_OVER_TIP = "This is already the recording as it was opened";
    private const string START_OVER_TITLE = "Start over?";
    private const string START_OVER_MESSAGE =
        "Everything you removed comes back and the parts are joined again. You can still undo this, or click an earlier step in History.";

    private const string START_OVER_CONFIRM = "Start over";
    private const string START_OVER_CANCEL = "Keep my changes";

    private readonly ObservableCollection<EditorHistoryEntry> _history = [];
    private int _historyIndex = -1;

    /// <summary>True while steps are being added or dropped, when the list's own selection moves are not the user's.</summary>
    private bool _rewritingHistory;

    /// <summary>Every step so far, oldest first; the one at <see cref="HistoryIndex"/> is the edit shown.</summary>
    public ObservableCollection<EditorHistoryEntry> History => _history;

    /// <summary>The step the editor is on. Setting it moves the edit to that step, as a click in the panel does.</summary>
    public int HistoryIndex
    {
        get => _historyIndex;
        set
        {
            if (!_rewritingHistory)
            {
                GoToStep(value);
            }
        }
    }

    /// <summary>Off while saving: the edit being written must not change under the save.</summary>
    public bool CanUndo => _historyIndex > 0 && !IsSaving;

    public bool CanRedo => _historyIndex < _history.Count - 1 && !IsSaving;

    /// <summary>True when steps have been undone and are still in the list, greyed: a new change replaces them.</summary>
    public bool HasStepsAhead => _historyIndex >= 0 && _historyIndex < _history.Count - 1;

    /// <summary>"Undo “Cut 0:12.0 – 0:19.0” (Ctrl+Z)": what undo would take back, or that there is nothing.</summary>
    public string UndoToolTip => _historyIndex > 0
        ? string.Format(CultureInfo.CurrentCulture, UNDO_FORMAT, _history[_historyIndex].Title)
        : NOTHING_TO_UNDO_TIP;

    /// <summary>What redo would bring back, or that there is nothing.</summary>
    public string RedoToolTip => HasStepsAhead
        ? string.Format(CultureInfo.CurrentCulture, REDO_FORMAT, _history[_historyIndex + 1].Title)
        : NOTHING_TO_REDO_TIP;

    /// <summary>True when there is something to start over from: the edit differs from the recording as opened.</summary>
    public bool CanStartOver => !IsSaving && _history.Count > 0 && Edits != null && !Edits.IsSameEdit(_history[0].Edits);

    public string StartOverToolTip => CanStartOver ? START_OVER_TIP : NOTHING_TO_START_OVER_TIP;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo() => GoToStep(_historyIndex - 1);

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo() => GoToStep(_historyIndex + 1);

    /// <summary>A click on a history entry: the edit goes to exactly that step, earlier or later.</summary>
    [RelayCommand]
    private void GoToHistory(EditorHistoryEntry? entry)
    {
        if (entry != null)
        {
            GoToStep(_history.IndexOf(entry));
        }
    }

    /// <summary>
    /// Back to the recording as it was opened, after asking: a new step ("Started over"), so it can be undone like any
    /// other and the steps before it stay in the list.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanStartOver))]
    private async Task StartOverAsync()
    {
        if (!CanStartOver
            || !await Dialogs.ConfirmAsync(START_OVER_TITLE, START_OVER_MESSAGE, START_OVER_CONFIRM, START_OVER_CANCEL, destructive: true)
            || !CanStartOver)
        {
            return;
        }

        var original = _history[0].Edits;
        if (Apply(EditorHistoryKind.StartedOver, STARTED_OVER_TITLE, _ => original))
        {
            ClearMarks();
        }
    }

    /// <summary>Starts the history afresh at "Opened recording", once the recording has been opened.</summary>
    private void StartHistory(EditDecisionList opened)
    {
        _rewritingHistory = true;
        try
        {
            _history.Clear();
            _history.Add(new EditorHistoryEntry(EditorHistoryKind.Opened, OPENED_TITLE, EntryResultText(opened), opened));
        }
        finally
        {
            _rewritingHistory = false;
        }

        _historyIndex = 0;
        Edits = opened;
        RaiseHistoryChanged();
    }

    /// <summary>Moves the edit to step <paramref name="index"/>; refused while saving or out of range.</summary>
    private void GoToStep(int index)
    {
        if (IsSaving || index < 0 || index >= _history.Count || index == _historyIndex)
        {
            // Said again, so a list that moved its own selection is put back where the history is.
            OnPropertyChanged(nameof(HistoryIndex));
            return;
        }

        _historyIndex = index;
        Edits = _history[index].Edits;
        ErrorText = string.Empty;
        RaiseHistoryChanged();
    }

    /// <summary>
    /// Runs one edit as a step in the history, named <paramref name="title"/>; false when it was refused (its reason is
    /// in <see cref="ErrorText"/>) or changed nothing. Steps that had been undone are dropped: this is a new branch.
    /// </summary>
    private bool Apply(EditorHistoryKind kind, string title, Func<EditDecisionList, EditDecisionList> operation)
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

        _rewritingHistory = true;
        try
        {
            while (_history.Count > _historyIndex + 1)
            {
                _history.RemoveAt(_history.Count - 1);
            }

            _history.Add(new EditorHistoryEntry(kind, title, EntryResultText(next), next));
            if (_history.Count > MAX_HISTORY)
            {
                _history.RemoveAt(1);
            }
        }
        finally
        {
            _rewritingHistory = false;
        }

        _historyIndex = _history.Count - 1;
        Edits = next;
        ErrorText = string.Empty;
        _guideDismissed = true;
        IsGuideRequested = false;
        RaiseHistoryChanged();
        return true;
    }

    private void RaiseHistoryChanged()
    {
        for (var index = 0; index < _history.Count; index++)
        {
            _history[index].IsCurrent = index == _historyIndex;
            _history[index].IsAhead = index > _historyIndex;
        }

        OnPropertyChanged(nameof(HistoryIndex));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        OnPropertyChanged(nameof(HasStepsAhead));
        OnPropertyChanged(nameof(UndoToolTip));
        OnPropertyChanged(nameof(RedoToolTip));
        OnPropertyChanged(nameof(CanStartOver));
        OnPropertyChanged(nameof(StartOverToolTip));
        OnPropertyChanged(nameof(ShowGuide));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
        StartOverCommand.NotifyCanExecuteChanged();
    }

    private static string EntryResultText(EditDecisionList edits) =>
        string.Format(CultureInfo.CurrentCulture, ENTRY_RESULT_FORMAT, DurationConverter.FormatTenths(edits.ResultDurationMs));

    private static string Range(long startMs, long endMs) =>
        DurationConverter.FormatTenths(Math.Min(startMs, endMs)) + RANGE_SEPARATOR + DurationConverter.FormatTenths(Math.Max(startMs, endMs));

    private static string At(string format, long ms) =>
        string.Format(CultureInfo.CurrentCulture, format, DurationConverter.FormatTenths(ms));

    /// <summary>"Deleted part …" when exactly one of the parts is removed, "Cut …" for any other stretch.</summary>
    private (EditorHistoryKind Kind, string Title) DescribeRemoval(long startMs, long endMs) =>
        Edits is { Segments.Count: > 1 } edits && edits.Segments.Contains(new TimeRange(startMs, endMs))
            ? (EditorHistoryKind.DeletedPart, string.Format(CultureInfo.CurrentCulture, DELETED_PART_FORMAT, Range(startMs, endMs)))
            : (EditorHistoryKind.Cut, string.Format(CultureInfo.CurrentCulture, CUT_FORMAT, Range(startMs, endMs)));

    private static string DescribeKeep(long startMs, long endMs) =>
        string.Format(CultureInfo.CurrentCulture, KEPT_ONLY_FORMAT, Range(startMs, endMs));

    /// <summary>"Trimmed start to 0:02.5", "Trimmed end to …", or both ends at once, from where the ends were.</summary>
    private string DescribeTrim(long startMs, long endMs)
    {
        var (start, end) = (Math.Min(startMs, endMs), Math.Max(startMs, endMs));
        if (Edits is not { } edits)
        {
            return string.Format(CultureInfo.CurrentCulture, TRIMMED_BOTH_FORMAT, Range(start, end));
        }

        var startMoved = start != edits.Kept[0].StartMs;
        var endMoved = end != edits.Kept[^1].EndMs;
        return startMoved && !endMoved ? At(TRIMMED_START_FORMAT, start)
            : endMoved && !startMoved ? At(TRIMMED_END_FORMAT, end)
            : string.Format(CultureInfo.CurrentCulture, TRIMMED_BOTH_FORMAT, Range(start, end));
    }

    /// <summary>"Restored Cut 2", or "Restored the trimmed start" / "end".</summary>
    private string DescribeRestore(long startMs, long endMs) =>
        string.Format(CultureInfo.CurrentCulture, RESTORED_FORMAT, RestoredName(startMs, endMs));

    /// <summary>A removed part's name, as the cuts list gives it: "Cut 2", "the trimmed start" or "the trimmed end".</summary>
    private string RestoredName(long startMs, long endMs) =>
        startMs <= 0 ? RESTORED_START_TEXT
        : endMs >= (Edits?.SourceDurationMs ?? 0) ? RESTORED_END_TEXT
        : Cuts.FirstOrDefault(cut => cut.StartMs == startMs)?.KindText ?? Range(startMs, endMs);
}
