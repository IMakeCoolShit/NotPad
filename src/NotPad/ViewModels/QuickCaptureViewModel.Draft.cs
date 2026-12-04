using NotPad.Core;

namespace NotPad.ViewModels;

internal sealed partial class QuickCaptureViewModel
{
    /// <summary>Writes the draft now, skipping the typing pause. Never throws, and writes nothing when nothing changed.</summary>
    public async Task FlushDraftAsync()
    {
        CancelDraftSave();
        try
        {
            await SaveDraftIfDirtyAsync();
        }
        catch (ObjectDisposedException)
        {
            // The store went with the shell; there is nothing left to write to.
            Log.Warn("QuickCapture - draft not flushed, the store is closed");
        }
    }

    /// <summary>
    /// Writes what is not yet anywhere else: the jot in flight, then the box's text. Skipped when the text has not changed
    /// since it was loaded or last written, so a draft that could not be read is never replaced by an empty box.
    /// </summary>
    private async Task SaveDraftIfDirtyAsync()
    {
        if (!_draftDirty && _inFlight == null)
        {
            return;
        }

        var content = _inFlight == null ? Text : Text.Length == 0 ? _inFlight : _inFlight + LINE_FEED + Text;
        _draftDirty = false;
        var saved = false;
        try
        {
            await drafts.SaveAsync(content, CancellationToken.None);
            saved = true;
        }
        finally
        {
            if (!saved)
            {
                // Still unwritten: the next pause, hide or shutdown tries again.
                _draftDirty = true;
            }
        }
    }

    private void ScheduleDraftSave()
    {
        CancelDraftSave();
        _draftCancellation = new CancellationTokenSource();
        _ = SaveDraftAfterPauseAsync(_draftCancellation.Token);
    }

    private void CancelDraftSave()
    {
        _draftCancellation?.Cancel();
        _draftCancellation?.Dispose();
        _draftCancellation = null;
    }

    private async Task SaveDraftAfterPauseAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(AppConstants.QUICK_NOTE_DRAFT_DEBOUNCE_MS, cancellationToken);
            await SaveDraftIfDirtyAsync();
        }
        catch (OperationCanceledException)
        {
            // A later keystroke, a send or a hide superseded this save.
        }
        catch (ObjectDisposedException)
        {
            Log.Warn("QuickCapture - draft not saved, the store is closed");
        }
    }
}
