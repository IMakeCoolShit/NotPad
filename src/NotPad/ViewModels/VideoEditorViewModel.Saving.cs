using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

internal sealed partial class VideoEditorViewModel
{
    internal const string CANCELLED_MESSAGE = "Cancelled — nothing was saved.";
    private const string SAVE_PROGRESS_FORMAT = "Saving the edited recording… {0:P0}";
    private const string SAVE_STARTING_TEXT = "Saving the edited recording…";
    private const string STOP_SAVING_TITLE = "Stop saving?";
    private const string STOP_SAVING_MESSAGE = "The edited recording is still being written. Stop now and nothing is saved.";
    private const string STOP_SAVING_CONFIRM = "Stop";
    private const string STOP_SAVING_CANCEL = "Keep saving";
    private const string DISCARD_TITLE = "Discard this edit?";
    private const string DISCARD_MESSAGE = "Your changes have not been saved. The original recording stays as it is either way.";
    private const string DISCARD_CONFIRM = "Discard";
    private const string DISCARD_CANCEL = "Keep editing";

    private CancellationTokenSource? _saveCancellation;

    /// <summary>True until the save reports progress: ffmpeg can take a moment to start, and 0% looks stuck.</summary>
    public bool IsSaveProgressUnknown => SaveProgress <= 0;

    public string SaveProgressText => IsSaveProgressUnknown
        ? SAVE_STARTING_TEXT
        : string.Format(CultureInfo.CurrentCulture, SAVE_PROGRESS_FORMAT, SaveProgress);

    /// <summary>Writes the edit as a new attachment beside the original, then raises <see cref="Saved"/>.</summary>
    /// <remarks>
    /// Refusals the user can act on (too short, ffmpeg missing or failing, the file gone) go to <see cref="ErrorText"/>
    /// and keep the edit, so nothing has to be redone; only an unexpected failure reaches the guarded error dialog. The
    /// confirmation is the shell's: this window closes as soon as the new tile is added.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var edits = OutputEdits;
            if (edits == null || !CanSave)
            {
                return;
            }

            Pause();
            IsSaving = true;
            SaveProgress = 0;
            ErrorText = string.Empty;
            Notice = string.Empty;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _saveCancellation = cancellation;
            using var name = _edits.ReserveEditedName(_source.DisplayName, _existingNames());
            try
            {
                Progress<double> progress = new(value => SaveProgress = value);
                var saved = await _edits.SaveAsync(_source, edits, SaveOptions, _noteId, name.Name, progress, cancellation.Token);

                // Marked before the tile is added: if adding it fails, Save must not write the same edit a second time.
                IsSaved = true;
                SaveProgress = 1;
                await _onSaved(saved);
                Saved?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException)
            {
                Notice = CANCELLED_MESSAGE;
            }
            catch (RecordingEditException exception)
            {
                ErrorText = exception.Message;
            }
            finally
            {
                _saveCancellation = null;
                IsSaving = false;
            }
        },
        nameof(SaveAsync));

    /// <summary>Stops a save in progress; nothing is left behind.</summary>
    [RelayCommand]
    private void CancelSave() => _saveCancellation?.Cancel();

    /// <summary>
    /// Whether the window may close now: asks before stopping a save or dropping unsaved cuts. True means close.
    /// </summary>
    public async Task<bool> ConfirmCloseAsync()
    {
        if (IsSaving)
        {
            if (!await Dialogs.ConfirmAsync(STOP_SAVING_TITLE, STOP_SAVING_MESSAGE, STOP_SAVING_CONFIRM, STOP_SAVING_CANCEL, destructive: true))
            {
                return false;
            }

            _saveCancellation?.Cancel();
            return true;
        }

        return !HasUnsavedEdits
            || await Dialogs.ConfirmAsync(DISCARD_TITLE, DISCARD_MESSAGE, DISCARD_CONFIRM, DISCARD_CANCEL, destructive: true);
    }
}
