using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Models;
using NotPad.Core.Recording.Editing;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>
/// The recording editor: a preview, a playhead, in/out marks and the kept ranges. Edits are an
/// <see cref="EditDecisionList"/> on an undo stack; saving writes a new attachment and never touches the original.
/// </summary>
/// <remarks>
/// Positions are always in source time, so the marks and the playhead mean the same moment however much has been cut;
/// the result's length is derived from the edit list rather than tracked alongside it. The editor window has no status
/// bar, so expected failures (nothing left, ffmpeg missing, a file gone) are shown in <see cref="StatusText"/> rather
/// than as a dialog.
/// </remarks>
internal sealed partial class VideoEditorViewModel : ViewModelBase, IDisposable
{
    private const string TITLE_PREFIX = "Edit — ";

    private readonly Attachment _source;
    private readonly Guid _noteId;
    private readonly IRecordingEditService _edits;
    private readonly IImageCodec _codec;
    private readonly Func<Attachment, Task> _onSaved;
    private readonly Func<IReadOnlyCollection<string>> _existingNames;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly PlaybackClock _clock;
    private readonly LatestOnlyLoader<double> _preview;
    private readonly Stack<EditDecisionList> _undo = [];
    private readonly Stack<EditDecisionList> _redo = [];

    private IVideoFrameSource? _frames;
    private bool _disposed;

    public VideoEditorViewModel(
        Attachment source,
        Guid noteId,
        IRecordingEditService edits,
        IImageCodec codec,
        Func<Attachment, Task> onSaved,
        Func<IReadOnlyCollection<string>> existingNames,
        IDialogService dialogs,
        ILogSink log,
        TimeProvider? time = null)
        : base(dialogs, log)
    {
        _source = source;
        _noteId = noteId;
        _edits = edits;
        _codec = codec;
        _onSaved = onSaved;
        _existingNames = existingNames;
        Title = TITLE_PREFIX + source.DisplayName;

        // The editor is its own window, often on another monitor: its questions and errors must open over it.
        OwnDialogsByOwnWindow();

        _clock = new PlaybackClock(time ?? TimeProvider.System, OnTick);
        _preview = new LatestOnlyLoader<double>(ChoosePreview, LoadPreviewAsync);
    }

    /// <summary>Raised once the edit has been saved and its tile added; the window closes on it.</summary>
    public event EventHandler? Saved;

    public string Title { get; }

    [ObservableProperty]
    public partial Bitmap? Preview { get; set; }

    /// <summary>The playhead, in source milliseconds.</summary>
    [ObservableProperty]
    public partial double PositionMs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(TrimToSelectionCommand), nameof(CutSelectionCommand))]
    public partial long? InMs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(TrimToSelectionCommand), nameof(CutSelectionCommand))]
    public partial long? OutMs { get; set; }

    [ObservableProperty]
    public partial bool IsPlaying { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsSaving { get; set; }

    /// <summary>True once the current edit has been written; any further change makes it a new, unsaved edit.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(HasUnsavedEdits))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsSaved { get; private set; }

    /// <summary>Save progress, 0 to 1.</summary>
    [ObservableProperty]
    public partial double SaveProgress { get; set; }

    /// <summary>The one line the editor says about the last thing that happened, or empty.</summary>
    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    /// <summary>What is kept; null until the recording has been opened.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(DurationMs), nameof(DurationText), nameof(KeptRanges), nameof(ResultDurationText), nameof(CanSave), nameof(HasUnsavedEdits), nameof(IsInCut))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial EditDecisionList? Edits { get; set; }

    /// <summary>True for a .nxrec, which decodes fast enough to play; an MP4 is stepped and scrubbed instead.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TogglePlayCommand))]
    public partial bool CanPlay { get; set; }

    public double DurationMs => Edits?.SourceDurationMs ?? 0;

    public IReadOnlyList<TimeRange> KeptRanges => Edits?.Kept ?? [];

    public string PositionText => DurationConverter.FormatTenths((long)PositionMs);

    public string DurationText => DurationConverter.FormatTenths((long)DurationMs);

    public string ResultDurationText => Edits == null
        ? string.Empty
        : $"Result {DurationConverter.FormatTenths(Edits.ResultDurationMs)} of {DurationConverter.FormatTenths(Edits.SourceDurationMs)}";

    public bool HasSelection => InMs.HasValue && OutMs.HasValue && OutMs.Value > InMs.Value;

    public bool CanUndo => _undo.Count > 0;

    public bool CanRedo => _redo.Count > 0;

    public bool CanSave => !IsSaving && !IsSaved && Edits != null && !Edits.IsUnchanged && Edits.IsSavable;

    /// <summary>True when the playhead is on a part that has been cut, so the preview can say so.</summary>
    public bool IsInCut => Edits != null && PositionMs < Edits.SourceDurationMs && Edits.ToResultMs((long)PositionMs) == null;

    /// <summary>True when closing now would lose an edit the user made.</summary>
    public bool HasUnsavedEdits => Edits != null && !Edits.IsUnchanged && !IsSaved;

    /// <summary>Opens the recording for preview and shows its first frame. Called once, when the window opens.</summary>
    [RelayCommand]
    private Task LoadAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (_frames != null || _disposed)
            {
                return;
            }

            IsLoading = true;
            try
            {
                var frames = await _edits.OpenPreviewAsync(_source, _lifetime.Token);
                if (_disposed)
                {
                    frames.Dispose();
                    return;
                }

                _frames = frames;
                if (frames.DurationMs <= 0)
                {
                    StatusText = EditDecisionList.NOTHING_TO_SAVE_MESSAGE;
                    return;
                }

                Edits = EditDecisionList.Whole(frames.DurationMs);
                CanPlay = frames.CanPlay;
                SetPosition(0);
            }
            catch (RecordingEditException exception)
            {
                StatusText = exception.Message;
            }
            finally
            {
                IsLoading = false;
            }
        },
        nameof(LoadAsync));

    [RelayCommand]
    private void MarkIn()
    {
        InMs = (long)PositionMs;
        if (OutMs <= InMs)
        {
            OutMs = null;
        }
    }

    [RelayCommand]
    private void MarkOut()
    {
        OutMs = (long)PositionMs;
        if (InMs >= OutMs)
        {
            InMs = null;
        }
    }

    [RelayCommand]
    private void ClearMarks()
    {
        InMs = null;
        OutMs = null;
    }

    /// <summary>Keeps only the marked part: both ends trimmed in one step.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void TrimToSelection()
    {
        if (Apply(edits => edits.Trim(InMs!.Value, OutMs!.Value)))
        {
            ClearMarks();
        }
    }

    /// <summary>Removes the marked part.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CutSelection()
    {
        if (Apply(edits => edits.Cut(InMs!.Value, OutMs!.Value)))
        {
            ClearMarks();
        }
    }

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private void Undo() => Step(_undo, _redo);

    [RelayCommand(CanExecute = nameof(CanRedo))]
    private void Redo() => Step(_redo, _undo);

    /// <summary>Moves one edit from <paramref name="from"/> into place, keeping the current one on <paramref name="to"/>.</summary>
    private void Step(Stack<EditDecisionList> from, Stack<EditDecisionList> to)
    {
        if (Edits == null || from.Count == 0)
        {
            return;
        }

        to.Push(Edits);
        Edits = from.Pop();
        ExplainWhyNotSavable();
        RaiseHistoryChanged();
    }

    /// <summary>Runs one edit as an undoable step; false when it was refused (its reason is in <see cref="StatusText"/>).</summary>
    private bool Apply(Func<EditDecisionList, EditDecisionList> operation)
    {
        if (Edits == null)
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
            StatusText = exception.Message;
            return false;
        }

        // A cut or trim inside a part already cut changes nothing, and must not leave an undo step that does nothing.
        if (ReferenceEquals(next, Edits) || next.Kept.SequenceEqual(Edits.Kept))
        {
            return false;
        }

        _undo.Push(Edits);
        _redo.Clear();
        Edits = next;
        ExplainWhyNotSavable();
        RaiseHistoryChanged();
        return true;
    }

    /// <summary>Says why Save is off when the edit is too short to save, or clears the line when it can be saved.</summary>
    private void ExplainWhyNotSavable() => StatusText = Edits?.WhyNotSavable ?? string.Empty;

    private void RaiseHistoryChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    // Any change after a save is a new edit, which can be saved in its turn.
    partial void OnEditsChanged(EditDecisionList? value) => IsSaved = false;

    partial void OnPositionMsChanged(double value)
    {
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(IsInCut));
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _clock.Dispose();
        _lifetime.Cancel();
        _saveCancellation?.Cancel();

        // The window is closing, so nothing is bound to the bitmap any more.
        var preview = Preview;
        Preview = null;
        preview?.Dispose();

        _frames?.Dispose();
        _frames = null;
        _lifetime.Dispose();
    }
}
