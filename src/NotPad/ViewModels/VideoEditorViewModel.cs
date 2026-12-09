using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Models;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Services;
using NotPad.ViewModels.Media;
using NotPad.ViewModels.Timeline;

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
    private const string FIRST_USE_HINT = "Click a clip to select it · Split and Delete are in the toolbar above it";
    private const string MARK_OUT_HINT = "Now move the playhead to where the part ends, then press Mark end";
    private const string SELECTION_HINT = "Press Delete to remove the selection · right-click it for Keep only";
    private const string PARTS_HINT = "Click a clip, then press Delete · right-click the timeline for more";
    private const string EDITED_HINT = "Happy with it? Press Export · your original recording stays as it is";
    private const string QUIET_HINT = "Orange stretches on the sound track are quiet · remove them in Audio, on the right";
    private const string SELECTION_FORMAT = "Selection {0}";
    private const string TRIM_TIP = "Keep only the selected part and remove the rest (T)";
    private const string CUT_TIP = "Remove the selected part (Delete)";
    private const string NO_SELECTION_TIP = "Nothing is selected yet. Split the recording, then click a part, or use Mark start and Mark end";
    private const string PLAY_TIP = "Play or pause (Space)";
    private const string NO_PLAY_TIP = "Play works once the recording has opened";
    private const string PLAY_TEXT = "Play";
    private const string PAUSE_TEXT = "Pause";
    private const string CLOSE_TEXT = "Close";
    private const string CANCEL_TEXT = "Cancel";
    private const string SAVE_TIP = "Save the result as a new recording beside the original (Ctrl+S)";
    private const string NOTHING_TO_SAVE_TIP = "Nothing to save yet: trim or cut a part first";
    private const string SAVED_TIP = "Saved";
    private const string RECORDING_POSITION_FORMAT = "{0} in recording";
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
    private readonly TimeProvider _time;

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

        _time = time ?? TimeProvider.System;
        _clock = new PlaybackClock(_time, OnTick);
        _preview = new LatestOnlyLoader<double>(ChoosePreview, LoadPreviewAsync);
        (Timeline, Inspector, Media) = StartSequence();
        Media.PropertyChanged += OnMediaChanged;
    }

    /// <summary>Raised once the edit has been saved and its tile added; the editor stays open.</summary>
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
    [NotifyPropertyChangedFor(nameof(NewCaptionWhenText), nameof(UseSelectionToolTip))]
    [NotifyCanExecuteChangedFor(nameof(TrimToSelectionCommand), nameof(CutSelectionCommand), nameof(ZoomToSelectionCommand))]
    public partial long? InMs { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectionText), nameof(TrimToolTip), nameof(CutToolTip), nameof(HintText))]
    [NotifyPropertyChangedFor(nameof(NewCaptionWhenText), nameof(UseSelectionToolTip))]
    [NotifyCanExecuteChangedFor(nameof(TrimToSelectionCommand), nameof(CutSelectionCommand), nameof(ZoomToSelectionCommand))]
    public partial long? OutMs { get; set; }

    /// <summary>
    /// The V1 or A1 clip selected on the timeline, as its part in source time, or null. Clicking a clip selects just
    /// that clip, as a major editor does, without marking a start and end; the part commands (speed, volume, mute,
    /// delete, keep only) act on it. Marking a start and end by hand lets go of it, so they act on the marks.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectionRange), nameof(SelectionText), nameof(TrimToolTip), nameof(CutToolTip), nameof(HintText))]
    [NotifyPropertyChangedFor(nameof(NewCaptionWhenText), nameof(UseSelectionToolTip))]
    [NotifyCanExecuteChangedFor(nameof(TrimToSelectionCommand), nameof(CutSelectionCommand), nameof(ZoomToSelectionCommand))]
    public partial TimeRange? SelectedPart { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayText))]
    public partial bool IsPlaying { get; set; }

    /// <summary>The thumbnails along the timeline; null until the recording is open.</summary>
    [ObservableProperty]
    public partial EditorFilmstrip? Filmstrip { get; private set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSave), nameof(NeedsCloseConfirmation), nameof(ShowCutNotice), nameof(ShowGuide))]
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
        nameof(PositionText), nameof(RecordingPositionText), nameof(ShowRecordingPosition), nameof(ShowGuide), nameof(MarkInToolTip), nameof(MarkOutToolTip),
        nameof(MutedRanges), nameof(EstimatedSizeText), nameof(CanSaveFrame), nameof(SaveFrameToolTip))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(OpenExportCommand), nameof(MarkInCommand), nameof(MarkOutCommand), nameof(SplitAtPlayheadCommand), nameof(SaveFrameCommand))]
    public partial EditDecisionList? Edits { get; private set; }

    /// <summary>True once the recording is open: a .nxrec plays from its frames, an MP4 streams with its sound.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayToolTip))]
    [NotifyCanExecuteChangedFor(nameof(TogglePlayCommand), nameof(ShuttleForwardCommand))]
    public partial bool CanPlay { get; set; }

    public double DurationMs => Edits?.SourceDurationMs ?? 0;

    public IReadOnlyList<TimeRange> KeptRanges => Edits?.Kept ?? [];

    /// <summary>The big clock: where the playhead is on the timeline, as the ruler reads, as every major editor shows it.</summary>
    public string PositionText => DurationConverter.FormatTenths(Edits == null ? (long)PositionMs : PlayheadResultMs);

    /// <summary>The big clock's total: how long the video on the timeline is, which is what Export writes.</summary>
    public string DurationText => DurationConverter.FormatTenths(Edits?.ResultDurationMs ?? (long)DurationMs);

    /// <summary>
    /// Beside the clock once the timeline differs from the recording (something removed, sped up or moved): where the
    /// playhead is in the original recording ("0:05.1 in recording"), or "Not in result" on a part cut away.
    /// </summary>
    public string RecordingPositionText => Edits is not { } edits || !ResultTimeDiffers(edits)
        ? string.Empty
        : IsInCut
            ? NOT_IN_RESULT_TEXT
            : string.Format(CultureInfo.CurrentCulture, RECORDING_POSITION_FORMAT, DurationConverter.FormatTenths((long)PositionMs));

    /// <summary>True once something has been removed, sped up or moved: before that, the two times are the same.</summary>
    public bool ShowRecordingPosition => Edits is { } edits && ResultTimeDiffers(edits);

    public string ResultDurationText => Edits == null
        ? string.Empty
        : $"Result {DurationConverter.FormatTenths(Edits.ResultDurationMs)} of {DurationConverter.FormatTenths(Edits.SourceDurationMs)}";

    /// <summary>How long the saved result will be, beside the Save button; empty before the recording is open.</summary>
    public string ResultText => Edits == null ? string.Empty : DurationConverter.FormatTenths(Edits.ResultDurationMs);

    /// <summary>Save's tooltip, which says why it is off: nothing changed yet, too little left, or already saved.</summary>
    public string SaveToolTip =>
        IsSaved ? SAVED_TIP
        : Edits == null || !HasSomethingToSave ? NOTHING_TO_SAVE_TIP
        : Edits.WhyNotSavable ?? (HasExportNameError ? ExportNameError : SAVE_TIP);

    /// <summary>True when the part commands have something to act on: a selected clip, or a marked stretch.</summary>
    public bool HasSelection => SelectionRange != null;

    /// <summary>What the part commands act on, in source time: the selected clip's part, else the marked stretch, else null.</summary>
    public TimeRange? SelectionRange =>
        SelectedPart ?? (InMs is { } inMs && OutMs is { } outMs && outMs > inMs ? new TimeRange(inMs, outMs) : null);

    /// <summary>The marked part's length, or empty when nothing is marked.</summary>
    public string SelectionText => HasSelection
        ? string.Format(CultureInfo.CurrentCulture, SELECTION_FORMAT, DurationConverter.FormatTenths(SelectionRange!.Value.EndMs - SelectionRange!.Value.StartMs))
        : string.Empty;

    public bool HasRecording => Edits != null;

    public bool HasError => ErrorText.Length > 0;

    public bool HasLoadFailure => LoadFailureText.Length > 0;

    /// <summary>What to do next, worked out from where the edit is; a refusal is <see cref="ErrorText"/> instead.</summary>
    public string HintText =>
        Notice.Length > 0 ? Notice
        : Edits == null ? string.Empty
        : PictureMode == PictureEditMode.Hide ? HIDE_HINT
        : PictureMode == PictureEditMode.Crop ? CROP_HINT
        : PictureMode == PictureEditMode.Arrow ? ARROW_HINT
        : PictureMode == PictureEditMode.Box ? BOX_HINT
        : PictureMode == PictureEditMode.Zoom ? (_zoomEndFor != null ? ZOOM_END_HINT : ZOOM_HINT)
        : Edits.HasChanges && Edits.WhyNotSavable is { } whyNot ? whyNot
        : HasSelection ? SELECTION_HINT
        : InMs.HasValue ? MARK_OUT_HINT
        : QuietParts.Count > 0 ? QUIET_HINT
        : Edits.Segments.Count > Edits.Kept.Count ? PARTS_HINT
        : !Edits.HasChanges ? FIRST_USE_HINT
        : EDITED_HINT;

    /// <summary>True when a moment of the result is not the same moment of the recording: a part is cut or plays faster.</summary>
    private static bool ResultTimeDiffers(EditDecisionList edits) => !edits.IsUnchanged || edits.SpedUp.Count > 0 || edits.IsReordered;

    /// <summary>Trim's tooltip, which says why it is off when nothing is marked.</summary>
    public string TrimToolTip => HasSelection ? TRIM_TIP : NO_SELECTION_TIP;

    /// <summary>Cut's tooltip, which says why it is off when nothing is marked.</summary>
    public string CutToolTip => HasSelection ? CUT_TIP : NO_SELECTION_TIP;

    /// <summary>The play button's label, which is also its accessible name.</summary>
    public string PlayText => IsPlaying ? PAUSE_TEXT : PLAY_TEXT;

    /// <summary>"Cancel" when closing would drop an edit, otherwise "Close": the button's label and accessible name.</summary>
    public string CloseText => HasUnsavedEdits && !_edits.KeepsEdits ? CANCEL_TEXT : CLOSE_TEXT;

    /// <summary>Play's tooltip, which says why it is off before the recording has opened.</summary>
    public string PlayToolTip => CanPlay ? PLAY_TIP : NO_PLAY_TIP;

    public bool CanSave => !IsSaving && !IsSaved && !IsAddingClip && Edits != null && HasSomethingToSave && Edits.IsSavable && !HasExportNameError;

    /// <summary>
    /// True when a save would make something new: the edit changed something, or (for an MP4) a save option was picked,
    /// so a video can be saved smaller or without its sound as it is.
    /// </summary>
    private bool HasSomethingToSave => Edits is { } edits && (edits.HasChanges || (IsVideoSource && !SaveOptions.IsDefault));

    /// <summary>True when the playhead is on a part that has been cut, so the preview can say so.</summary>
    public bool IsInCut => Edits != null && PositionMs < Edits.SourceDurationMs && Edits.ToResultMs((long)PositionMs) == null;

    /// <summary>True when closing now would lose an edit the user made.</summary>
    public bool HasUnsavedEdits => Edits != null && Edits.HasChanges && !IsSaved;

    /// <summary>True when closing must ask first: a save would be stopped, or an edit lost.</summary>
    /// <remarks>Where edits are kept as they are made, closing loses nothing, so only a save under way asks.</remarks>
    public bool NeedsCloseConfirmation => IsSaving || (HasUnsavedEdits && !_edits.KeepsEdits);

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

                SetPictureSize(frames.Width, frames.Height);
                Filmstrip = new EditorFilmstrip(frames, Log);
                OfferSizesFor(frames.Width, frames.Height);
                StartHistory(EditDecisionList.Whole(frames.DurationMs));
                CanPlay = frames.CanPlay || CanStream(frames);
                SetPosition(0);
                OpenSound(frames);
                await ResumeKeptEditAsync(frames.DurationMs);

                // The Media tab is open from the start, so its tiles are read now rather than when it is first picked.
                if (Media.SelectedTab == MediaTab.Media)
                {
                    await Media.LoadClipsCommand.ExecuteAsync(null);
                }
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

    /// <summary>
    /// Escape: leaves Hide or Crop, else lets go of a selected hidden area or caption, else drops the marks; with none
    /// of those, asks to close (which stops a save, after asking).
    /// </summary>
    [RelayCommand]
    private void Dismiss()
    {
        if (!IsSaving && CloseOverlay())
        {
            return;
        }

        if (!IsSaving && PictureMode != PictureEditMode.None)
        {
            PictureMode = PictureEditMode.None;
            return;
        }

        if (!IsSaving && Timeline.IsRazor)
        {
            Timeline.Tool = TimelineTool.Select;
            return;
        }

        if (!IsSaving && SelectedLookId != null)
        {
            SelectedLookId = null;
            return;
        }

        if (!IsSaving && (Timeline.SelectedClip != null || Timeline.SelectedCut != null || Timeline.SelectedKeyframeId != null || SelectedPart != null))
        {
            Timeline.Select(null);
            SelectedPart = null;
            return;
        }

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
    public void TrimEnds(long startMs, long endMs) => Apply(DescribeTrim(startMs, endMs), edits => edits.Reframe(startMs, endMs));

    /// <summary>Keeps only the marked part: both ends trimmed in one step. Not on a locked V1.</summary>
    [RelayCommand(CanExecute = nameof(CanTrimToSelection))]
    private void TrimToSelection()
    {
        var (start, end) = (SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs);
        if (Apply(DescribeKeep(start, end), edits => edits.Trim(start, end)))
        {
            ClearMarks();
            SelectedPart = null;

            // The playhead was at Mark end, now the trimmed edge: it goes to the start of what is kept, ready to play it.
            JumpTo(Edits?.Kept[0].StartMs ?? start);
        }
    }

    private bool CanTrimToSelection() => HasSelection && !IsTrackLocked(SequenceTrackKind.Video);

    /// <summary>Removes the marked part.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void CutSelection()
    {
        var (start, end) = (SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs);
        if (Apply(DescribeRemoval(start, end), edits => edits.Cut(start, end)))
        {
            ClearMarks();
            SelectedPart = null;
        }
    }

    // Any change after a save is a new edit, which can be saved in its turn; a passing notice was about the old one.
    partial void OnEditsChanged(EditDecisionList? value)
    {
        IsSaved = false;
        Notice = string.Empty;
        Exported = null;
        RefreshActionsAtPlayhead(always: true);
        RefreshQuietParts();
        RaisePictureChanged();
        RaiseSpeedAndSoundChanged();
        OnEditsChangedForClips(value);
        RaiseLanesChanged();
        RaiseShapePreviewChanged();
        OnEditsChangedForSequence(value);
    }

    partial void OnIsSavingChanged(bool value)
    {
        IsExportOpen &= !value;
        RaiseSpeedAndSoundChanged();
        RaiseHistoryChanged();
        RefreshActionsAtPlayhead(always: true);
        RaiseSoundEditsChanged();
        OnPropertyChanged(nameof(CanSaveFrame));
        SaveFrameCommand.NotifyCanExecuteChanged();
        StartHidingCommand.NotifyCanExecuteChanged();
        StartCropCommand.NotifyCanExecuteChanged();
        AddCaptionCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanAddClip));
        AddClipCommand.NotifyCanExecuteChanged();
        AddClipFromFileCommand.NotifyCanExecuteChanged();
        RaiseAimHereChanged();
        if (value)
        {
            PictureMode = PictureEditMode.None;
        }
    }

    // Thumbnails wait while playing: the decoder playing the video comes first.
    partial void OnIsPlayingChanged(bool value)
    {
        if (Filmstrip != null)
        {
            Filmstrip.IsPaused = value;
        }
    }

    partial void OnInMsChanged(long? value)
    {
        LetGoOfPartForMarks();
        RaiseLanesChanged();
        Notice = string.Empty;
        RefreshActionsAtPlayhead();
        RaiseSpeedAndSoundChanged();
    }

    partial void OnOutMsChanged(long? value)
    {
        LetGoOfPartForMarks();
        RaiseLanesChanged();
        Notice = string.Empty;
        RefreshActionsAtPlayhead();
        RaiseSpeedAndSoundChanged();
    }

    partial void OnSelectedPartChanged(TimeRange? value)
    {
        RaiseLanesChanged();
        RefreshActionsAtPlayhead();
        RaiseSpeedAndSoundChanged();
    }

    /// <summary>A start and end marked by hand are what the part commands act on now: the selected clip is let go.</summary>
    private void LetGoOfPartForMarks()
    {
        if (SelectedPart != null && InMs is { } inMs && OutMs is { } outMs && outMs > inMs)
        {
            SelectedPart = null;
        }
    }

    partial void OnPositionMsChanged(double value)
    {
        OnPropertyChanged(nameof(PositionText));
        OnPropertyChanged(nameof(RecordingPositionText));
        OnPropertyChanged(nameof(IsInCut));
        OnPropertyChanged(nameof(ShowCutNotice));
        OnPropertyChanged(nameof(PlayheadResultMs));
        OnPropertyChanged(nameof(LookPositionMs));
        RefreshFadePart();
        RefreshActionsAtPlayhead();
        RaiseAimHereChanged();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CancelClipWork();
        _disposed = true;
        DisposeSequence();
        _clock.Dispose();
        _lifetime.Cancel();
        _saveCancellation?.Cancel();
        _toastCancellation?.Cancel();
        _toastCancellation?.Dispose();
        _keepDelay?.Dispose();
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
