using NotPad.Core.Models;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>Milliseconds the compositor is given to finish minimising before a capture.</summary>
    private const int CAPTURE_SETTLE_MS = 250;

    /// <summary>False whenever there is no window, which is the honest answer during shutdown.</summary>
    public bool IsStatusVisibleToUser => View?.IsStatusVisibleToUser ?? false;

    public async Task OpenNoteForCaptureAsync(CancellationToken cancellationToken = default)
    {
        // A chord pressed while the tabs are still being restored must not add a note beside the one about to be selected.
        await _initialized.Task;
        if (SelectedTab != null || _disposed)
        {
            return;
        }

        var tab = ActivateTab(AddTab(await CreateNoteInScopeAsync(cancellationToken)));
        await PersistTabOrderAsync(cancellationToken);

        // Loaded here rather than left to the selection's own load, so the capture that asked sees the note at once.
        await Attachments.LoadAsync(tab.Id, cancellationToken);
        await RefreshNotesAsync(cancellationToken);
    }

    public async Task PrepareForCaptureAsync(bool hideWindow)
    {
        if (!hideWindow)
        {
            return;
        }

        View?.MinimiseForCapture();

        // Without this the capture lands during the minimise animation and the screenshot is a
        // picture of the application fading out.
        await Task.Delay(CAPTURE_SETTLE_MS);
    }

    public void FinishCapture() => View?.RestoreFromCapture();

    public Task<RegionSelection> SelectCaptureRegionAsync() =>
        View?.SelectCaptureRegionAsync() ?? Task.FromResult(RegionSelection.WholeScreen);

    public void ShowRecordingIndicator(Func<Task> stopAsync) => View?.ShowRecordingIndicator(stopAsync);

    public void UpdateRecordingIndicator(RecordingIndicatorState state) => View?.UpdateRecordingIndicator(state);

    /// <summary>The pill's click handler is <c>async void</c>; this is where an escape from it is logged.</summary>
    public void ReportRecordingIndicatorFailure(Exception exception) =>
        Log.Error("MainWindowViewModel - The recording pill's Stop failed.", exception);

    public void HideRecordingIndicator() => View?.HideRecordingIndicator();

    /// <summary>Opens the viewer on one attachment, with its siblings for next/previous.</summary>
    /// <remarks>
    /// The window is given the ViewModel <i>before</i> it is loaded, because handing it over is
    /// what disposes the previous one. Loading first meant a second reader and up to a cache of
    /// decoded frames were resident alongside the ones they were replacing — and a load that threw
    /// left the new ViewModel owned by nobody, with its file handle open for the life of the
    /// process, which on Windows also blocks deleting that attachment.
    /// </remarks>
    public async Task OpenViewerAsync(
        IReadOnlyList<Attachment> attachments, Guid selectedId, bool startAnnotating = false, long? startPositionMs = null)
    {
        var view = View;
        if (view == null)
        {
            return;
        }

        var viewer = CreateViewer();

        try
        {
            await view.ShowViewerAsync(viewer);
            await viewer.ShowAsync(attachments, selectedId, startAnnotating, startPositionMs);
        }
        catch
        {
            // Nothing else owns it on this path, and it may already hold a reader and a file handle.
            viewer.Dispose();
            throw;
        }
    }

    /// <summary>Refreshes one note's badge, without rebuilding the whole board.</summary>
    public async Task NotifyAttachmentsChangedAsync(Guid noteId)
    {
        var row = FindRow(noteId);
        if (row == null)
        {
            // The note is not on the current page — or the search filtered it out — so there is no
            // badge to correct and no reason to re-query two hundred rows.
            return;
        }

        row.AttachmentCount = await _attachmentRows.CountForNoteAsync(noteId, CancellationToken.None);
    }

    public Task NotifyAttachmentRemovedAsync(Guid attachmentId) =>
        View?.NotifyViewerAttachmentRemovedAsync(attachmentId) ?? Task.CompletedTask;

    /// <summary>A fresh viewer ViewModel. The window disposes whichever one it is showing.</summary>
    /// <remarks>
    /// One instance per open rather than one for the lifetime of the app: a viewer holds a
    /// recording reader, a decode task and a cache of decoded frames, and keeping that resident
    /// after the window is closed would be tens of megabytes held for nothing.
    /// </remarks>
    private ViewerWindowViewModel CreateViewer() =>
        new(_fileStore, _codec, _attachmentService, _thumbnails, Attachments.RefreshItemAsync, Dialogs, Log);
}
