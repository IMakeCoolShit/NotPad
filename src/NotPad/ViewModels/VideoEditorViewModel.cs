using System.Globalization;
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
/// bar: what to do next is <see cref="HintText"/>, worked out from the state; expected failures (nothing left, ffmpeg
/// missing, a file gone) are <see cref="ErrorText"/>, shown in a banner rather than as a dialog.
/// </remarks>
internal sealed partial class VideoEditorViewModel : ViewModelBase, IDisposable
{
    private const string TITLE_PREFIX = "Edit recording — ";
    private const string FIRST_USE_HINT = "Drag the blue ends to trim · S splits at the playhead · I and O mark a part to cut · right-click for more";
    private const string MARK_OUT_HINT = "Now set the end of the part: move the playhead and press O.";
    private const string SELECTION_HINT = "Delete removes the selection · T keeps only it · Z zooms to it · Esc lets go";
    private const string PARTS_HINT = "Click a part to select it, then Delete removes it · the × on a split joins it · right-click for more";
    private const string EDITED_HINT = "Save as new writes a copy beside the original, which stays as it is.";
    private const string SELECTION_FORMAT = "Selection {0}";
    private const string TRIM_TIP = "Keep only the selection (T)";
    private const string CUT_TIP = "Remove the selection (Delete)";
    private const string NO_SELECTION_TIP = "Mark a part first: I and O, or Shift-drag on the timeline";
    private const string PLAY_TIP = "Play the kept parts or pause (Space) · L plays, again faster · K pauses · J goes back";
    private const string NO_PLAY_TIP = "Play works once the recording has opened";
    private const string PLAY_TEXT = "Play";
    private const string PAUSE_TEXT = "Pause";
    private const string CLOSE_TEXT = "Close";
    private const string CANCEL_TEXT = "Cancel";
    private const string SAVE_TIP = "Save the result as a new recording beside the original (Ctrl+S)";
    private const string NOTHING_TO_SAVE_TIP = "Nothing to save yet: trim or cut a part first";
    private const string SAVED_TIP = "Saved";
    private const string RESULT_POSITION_FORMAT = "{0} in result";
    private const string NOT_IN_RESULT_TEXT = "Not in result";

    /// <summary>How far past its own size a small recording is drawn, to use a big window; smoothed, never blocky.</summary>
    internal const double PREVIEW_UPSCALE_LIMIT = 2;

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
        WatchViewport();
    }

    /// <summary>Raised once the edit has been saved and its tile added; the window closes on it.</summary>
    public event EventHandler? Saved;

    /// <summary>Escape with nothing left to clear: the window closes, asking first if anything would be lost.</summary>
    public event EventHandler? CloseRequested;

    public string Title { get; }

    [ObservableProperty]
    public partial Bitmap? Preview { get; set; }

    /// <summary>
    /// The largest the picture is drawn: up to <see cref="PREVIEW_UPSCALE_LIMIT"/> times the recording's own size, so a
    /// small capture fills a big window without turning to mush, and the smaller frames shown while playing are drawn as
    /// large as the still ones. Unbounded until it is open.
    /// </summary>
    [ObservableProperty]
    public partial double PreviewMaxWidth { get; private set; } = double.PositiveInfinity;

    /// <summary>See <see cref="PreviewMaxWidth"/>.</summary>
    [ObservableProperty]
    public partial double PreviewMaxHeight { get; private set; } = double.PositiveInfinity;

    /// <summary>The playhead, in source milliseconds.</summary>
    [ObservableProperty]
    public partial double PositionMs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectionText), nameof(TrimToolTip), nameof(CutToolTip), nameof(HintText))]
    [NotifyCanExecuteChangedFor(nameof(TrimToSelectionCommand), nameof(CutSelectionCommand), nameof(ZoomToSelectionCommand))]
    public partial long? InMs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectionText), nameof(TrimToolTip), nameof(CutToolTip), nameof(HintText))]
    [NotifyCanExecuteChangedFor(nameof(TrimToSelectionCommand), nameof(CutSelectionCommand), nameof(ZoomToSelectionCommand))]
    public partial long? OutMs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayText))]
    public partial bool IsPlaying { get; set; }

    /// <summary>The thumbnails along the timeline; null until the recording is open.</summary>
    [ObservableProperty]
    public partial EditorFilmstrip? Filmstrip { get; private set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(NeedsCloseConfirmation), nameof(ShowCutNotice))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsSaving { get; set; }

    /// <summary>True once the current edit has been written; any further change makes it a new, unsaved edit.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(HasUnsavedEdits), nameof(NeedsCloseConfirmation), nameof(CloseText), nameof(SaveToolTip))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    public partial bool IsSaved { get; private set; }

    /// <summary>Save progress, 0 to 1.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SaveProgressText), nameof(IsSaveProgressUnknown))]
    public partial double SaveProgress { get; set; }

    /// <summary>A refusal or failure the user has to see (nothing left, ffmpeg missing, the file gone), or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorText { get; set; } = string.Empty;

    /// <summary>Why the recording could not be opened, shown in place of the picture, or empty.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLoadFailure))]
    public partial string LoadFailureText { get; set; } = string.Empty;

    /// <summary>A passing word on the last thing that happened (a save stopped), shown until the next change.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HintText))]
    public partial string Notice { get; set; } = string.Empty;

    /// <summary>What is kept; null until the recording has been opened.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(DurationMs), nameof(DurationText), nameof(KeptRanges), nameof(ResultDurationText), nameof(CanSave), nameof(HasUnsavedEdits),
        nameof(NeedsCloseConfirmation), nameof(CloseText), nameof(HasRecording), nameof(IsInCut), nameof(ShowCutNotice), nameof(HintText),
        nameof(SaveToolTip), nameof(ResultText), nameof(Segments), nameof(Cuts), nameof(HasCuts), nameof(CutsSummaryText), nameof(CutsCountText),
        nameof(ResultPositionText), nameof(ShowResultPosition))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(MarkInCommand), nameof(MarkOutCommand), nameof(SplitAtPlayheadCommand))]
    public partial EditDecisionList? Edits { get; set; }

    /// <summary>True once the recording is open: a .nxrec plays from its frames, an MP4 streams with its sound.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayToolTip))]
    [NotifyCanExecuteChangedFor(nameof(TogglePlayCommand), nameof(ShuttleForwardCommand))]
    public partial bool CanPlay { get; set; }

    public double DurationMs => Edits?.SourceDurationMs ?? 0;

    public IReadOnlyList<TimeRange> KeptRanges => Edits?.Kept ?? [];

    public string PositionText => DurationConverter.FormatTenths((long)PositionMs);

    public string DurationText => DurationConverter.FormatTenths((long)DurationMs);

    /// <summary>
    /// Where the playhead falls in the saved result ("0:05.1 in result"), beside the source time once something has been
    /// removed, so the two clocks can be told apart; "Not in result" on a cut part.
    /// </summary>
    public string ResultPositionText => Edits is not { IsUnchanged: false } edits
        ? string.Empty
        : edits.ToResultMs((long)PositionMs) is { } resultMs
            ? string.Format(CultureInfo.CurrentCulture, RESULT_POSITION_FORMAT, DurationConverter.FormatTenths(resultMs))
            : NOT_IN_RESULT_TEXT;

    /// <summary>True once something has been removed: before that, result time is source time and needs no second clock.</summary>
    public bool ShowResultPosition => Edits is { IsUnchanged: false };

    public string ResultDurationText => Edits == null
        ? string.Empty
        : $"Result {DurationConverter.FormatTenths(Edits.ResultDurationMs)} of {DurationConverter.FormatTenths(Edits.SourceDurationMs)}";

    /// <summary>How long the saved result will be, beside the Save button; empty before the recording is open.</summary>
    public string ResultText => Edits == null ? string.Empty : DurationConverter.FormatTenths(Edits.ResultDurationMs);

    /// <summary>Save's tooltip, which says why it is off: nothing changed yet, too little left, or already saved.</summary>
    public string SaveToolTip =>
        IsSaved ? SAVED_TIP
        : Edits == null || Edits.IsUnchanged ? NOTHING_TO_SAVE_TIP
        : Edits.WhyNotSavable ?? SAVE_TIP;

    public bool HasSelection => InMs.HasValue && OutMs.HasValue && OutMs.Value > InMs.Value;

    /// <summary>The marked part's length, or empty when nothing is marked.</summary>
    public string SelectionText => HasSelection
        ? string.Format(CultureInfo.CurrentCulture, SELECTION_FORMAT, DurationConverter.FormatTenths(OutMs!.Value - InMs!.Value))
        : string.Empty;

    public bool HasRecording => Edits != null;

    public bool HasError => ErrorText.Length > 0;

    public bool HasLoadFailure => LoadFailureText.Length > 0;

    /// <summary>What to do next, worked out from where the edit is; a refusal is <see cref="ErrorText"/> instead.</summary>
    public string HintText =>
        Notice.Length > 0 ? Notice
        : Edits == null ? string.Empty
        : !Edits.IsUnchanged && Edits.WhyNotSavable is { } whyNot ? whyNot
        : HasSelection ? SELECTION_HINT
        : InMs.HasValue ? MARK_OUT_HINT
        : Edits.Segments.Count > Edits.Kept.Count ? PARTS_HINT
        : Edits.IsUnchanged ? FIRST_USE_HINT
        : EDITED_HINT;

    /// <summary>Trim's tooltip, which says why it is off when nothing is marked.</summary>
    public string TrimToolTip => HasSelection ? TRIM_TIP : NO_SELECTION_TIP;

    /// <summary>Cut's tooltip, which says why it is off when nothing is marked.</summary>
    public string CutToolTip => HasSelection ? CUT_TIP : NO_SELECTION_TIP;

    /// <summary>The play button's label, which is also its accessible name.</summary>
    public string PlayText => IsPlaying ? PAUSE_TEXT : PLAY_TEXT;

    /// <summary>"Cancel" when closing would drop an edit, otherwise "Close": the button's label and accessible name.</summary>
    public string CloseText => HasUnsavedEdits ? CANCEL_TEXT : CLOSE_TEXT;

    /// <summary>Play's tooltip, which says why it is off before the recording has opened.</summary>
    public string PlayToolTip => CanPlay ? PLAY_TIP : NO_PLAY_TIP;

    /// <summary>Off while saving: the edit being written must not change under the save.</summary>
    public bool CanUndo => _undo.Count > 0 && !IsSaving;

    public bool CanRedo => _redo.Count > 0 && !IsSaving;

    public bool CanSave => !IsSaving && !IsSaved && Edits != null && !Edits.IsUnchanged && Edits.IsSavable;

    /// <summary>True when the playhead is on a part that has been cut, so the preview can say so.</summary>
    public bool IsInCut => Edits != null && PositionMs < Edits.SourceDurationMs && Edits.ToResultMs((long)PositionMs) == null;

    /// <summary>True when closing now would lose an edit the user made.</summary>
    public bool HasUnsavedEdits => Edits != null && !Edits.IsUnchanged && !IsSaved;

    /// <summary>True when closing must ask first: a save would be stopped, or an edit lost.</summary>
    public bool NeedsCloseConfirmation => IsSaving || HasUnsavedEdits;

    /// <summary>The cut notice, which the save overlay would only clutter.</summary>
    public bool ShowCutNotice => IsInCut && !IsSaving;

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
                    LoadFailureText = RecordingEditService.NO_FRAMES_MESSAGE;
                    return;
                }

                if (frames.Width > 0 && frames.Height > 0)
                {
                    PreviewMaxWidth = frames.Width * PREVIEW_UPSCALE_LIMIT;
                    PreviewMaxHeight = frames.Height * PREVIEW_UPSCALE_LIMIT;
                }

                Filmstrip = new EditorFilmstrip(frames, Log);
                Edits = EditDecisionList.Whole(frames.DurationMs);
                Viewport.Reset(frames.DurationMs);
                CanPlay = frames.CanPlay || CanStream(frames);
                SetPosition(0);
                OpenSound(frames);
            }
            catch (RecordingEditException exception)
            {
                LoadFailureText = exception.Message;
            }
            finally
            {
                IsLoading = false;
            }
        },
        nameof(LoadAsync));

    [RelayCommand(CanExecute = nameof(HasRecording))]
    private void MarkIn()
    {
        InMs = (long)PositionMs;
        if (OutMs <= InMs)
        {
            OutMs = null;
        }
    }

    [RelayCommand(CanExecute = nameof(HasRecording))]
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

    /// <summary>Escape: drops the marks if there are any, otherwise asks to close (which stops a save, after asking).</summary>
    [RelayCommand]
    private void Dismiss()
    {
        if (!IsSaving && (InMs.HasValue || OutMs.HasValue))
        {
            ClearMarks();
            return;
        }

        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void DismissError() => ErrorText = string.Empty;

    /// <summary>Moves the outer ends of what is kept, as dragging the timeline's end handles does: one undo step.</summary>
    public void TrimEnds(long startMs, long endMs) => Apply(edits => edits.Reframe(startMs, endMs));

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
        ErrorText = string.Empty;
        RaiseHistoryChanged();
    }

    /// <summary>Runs one edit as an undoable step; false when it was refused (its reason is in <see cref="ErrorText"/>).</summary>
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
            ErrorText = exception.Message;
            return false;
        }

        // A cut or trim inside a part already cut changes nothing, and must not leave an undo step that does nothing.
        if (next.IsSameEdit(Edits))
        {
            return false;
        }

        _undo.Push(Edits);
        _redo.Clear();
        Edits = next;
        ErrorText = string.Empty;
        RaiseHistoryChanged();
        return true;
    }

    private void RaiseHistoryChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
        UndoCommand.NotifyCanExecuteChanged();
        RedoCommand.NotifyCanExecuteChanged();
    }

    // Any change after a save is a new edit, which can be saved in its turn; a passing notice was about the old one.
    partial void OnEditsChanged(EditDecisionList? value)
    {
        IsSaved = false;
        Notice = string.Empty;
    }

    partial void OnIsSavingChanged(bool value) => RaiseHistoryChanged();

    // Thumbnails wait while playing: the decoder playing the video comes first.
    partial void OnIsPlayingChanged(bool value)
    {
        if (Filmstrip != null)
        {
            Filmstrip.IsPaused = value;
        }
    }

    partial void OnInMsChanged(long? value) => Notice = string.Empty;

    partial void OnOutMsChanged(long? value) => Notice = string.Empty;

    partial void OnPositionMsChanged(double value)
    {
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(ResultPositionText));
        OnPropertyChanged(nameof(IsInCut));
        OnPropertyChanged(nameof(ShowCutNotice));
        Viewport.Reveal(value, IsPlaying);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Viewport.Changed -= OnViewportChanged;
        _clock.Dispose();
        _lifetime.Cancel();
        _saveCancellation?.Cancel();
        DisposeSound();

        // The window is closing, so nothing is bound to the bitmap any more.
        var preview = Preview;
        Preview = null;
        preview?.Dispose();

        Filmstrip?.Dispose();
        _frames?.Dispose();
        _frames = null;
        _lifetime.Dispose();
    }
}
