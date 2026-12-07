using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

internal sealed partial class VideoEditorViewModel
{
    internal const string CANCELLED_MESSAGE = "Cancelled — nothing was saved.";
    private const string SAVED_FORMAT = "Saved as {0}";
    private const string STOP_SAVING_TITLE = "Stop saving?";
    private const string STOP_SAVING_MESSAGE = "The edited recording is still being written. Stop now and nothing is saved.";
    private const string STOP_SAVING_CONFIRM = "Stop";
    private const string STOP_SAVING_CANCEL = "Keep saving";
    private const string DISCARD_TITLE = "Discard this edit?";
    private const string DISCARD_MESSAGE = "The cuts you made have not been saved. The original recording is unchanged either way.";
    private const string DISCARD_CONFIRM = "Discard";
    private const string DISCARD_CANCEL = "Keep editing";

    // Names other editor windows are saving under right now: their tiles do not exist yet, so two editors saving at
    // once would otherwise both pick the same "(edited)" name. Only touched on the UI thread.
    private static readonly HashSet<string> _namesBeingSaved = new(StringComparer.Ordinal);

    private CancellationTokenSource? _saveCancellation;

    /// <summary>Writes the edit as a new attachment beside the original, then raises <see cref="Saved"/>.</summary>
    /// <remarks>
    /// Refusals the user can act on (too short, ffmpeg missing or failing, the file gone) go to <see cref="StatusText"/>
    /// and keep the edit, so nothing has to be redone; only an unexpected failure reaches the guarded error dialog.
    /// </remarks>
    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var edits = Edits;
            if (edits == null || !CanSave)
            {
                return;
            }

            Pause();
            IsSaving = true;
            SaveProgress = 0;
            StatusText = string.Empty;
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _saveCancellation = cancellation;
            var name = RecordingEditService.EditedName(_source.DisplayName, [.. _existingNames(), .. _namesBeingSaved]);
            _namesBeingSaved.Add(name);
            try
            {
                Progress<double> progress = new(value => SaveProgress = value);
                var saved = await _edits.SaveAsync(_source, edits, _noteId, name, progress, cancellation.Token);

                // Marked before the tile is added: if adding it fails, Save must not write the same edit a second time.
                _saved = true;
                OnPropertyChanged(nameof(HasUnsavedEdits));
                OnPropertyChanged(nameof(CanSave));
                SaveCommand.NotifyCanExecuteChanged();
                SaveProgress = 1;
                StatusText = string.Format(CultureInfo.CurrentCulture, SAVED_FORMAT, saved.DisplayName);
                await _onSaved(saved);
                Saved?.Invoke(this, EventArgs.Empty);
            }
            catch (OperationCanceledException)
            {
                StatusText = CANCELLED_MESSAGE;
            }
            catch (InvalidOperationException exception)
            {
                StatusText = exception.Message;
            }
            finally
            {
                _namesBeingSaved.Remove(name);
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
