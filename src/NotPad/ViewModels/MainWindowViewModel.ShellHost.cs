using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Microphone;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>Milliseconds the compositor is given to finish minimising before a capture.</summary>
    private const int CAPTURE_SETTLE_MS = 250;

    /// <summary>False whenever there is no window, which is the honest answer during shutdown.</summary>
    public bool IsStatusVisibleToUser => View?.IsStatusVisibleToUser ?? false;

    /// <summary>False whenever there is no window: nothing of the app can be in the shot.</summary>
    public bool IsWindowInTheShot => View?.IsWindowInTheShot ?? false;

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

        // Otherwise the capture lands during the minimise animation.
        await Task.Delay(CAPTURE_SETTLE_MS);
    }

    public void FinishCapture() => View?.RestoreFromCapture();

    public Task<RegionSelection> SelectCaptureRegionAsync() =>
        View?.SelectCaptureRegionAsync() ?? Task.FromResult(RegionSelection.WholeScreen);

    public Core.Capture.IScreenCaptureFactory? CreateAppWindowCapture() => View?.CreateAppWindowCapture();

    public void ShowRecordingIndicator(Func<Task> stopAsync) => View?.ShowRecordingIndicator(stopAsync);

    public void UpdateRecordingIndicator(RecordingIndicatorState state) => View?.UpdateRecordingIndicator(state);

    /// <summary>The pill's click handler is <c>async void</c>; this is where an escape from it is logged.</summary>
    public void ReportRecordingIndicatorFailure(Exception exception) =>
        Log.Error("MainWindowViewModel - The recording pill's Stop failed.", exception);

    public void HideRecordingIndicator() => View?.HideRecordingIndicator();

    /// <summary>Opens the viewer on one attachment, with its siblings for next/previous.</summary>
    /// <remarks>
    /// The window is given the ViewModel before it is loaded, because handing it over disposes the previous one;
    /// loading first would keep two readers and frame caches resident at once.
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

    public Task OpenVideoEditorAsync(
        Attachment source, Guid noteId, Func<Attachment, Task> onSaved, Func<IReadOnlyCollection<string>> existingNames) =>
        ShowVideoEditorAsync(CreateVideoEditor(source, noteId, onSaved, existingNames));

    /// <summary>Refreshes one note's badge, without rebuilding the whole board.</summary>
    public async Task NotifyAttachmentsChangedAsync(Guid noteId)
    {
        var row = FindRow(noteId);
        if (row == null)
        {
            // Not on the current page or filtered out by the search: no badge to correct.
            return;
        }

        row.AttachmentCount = await _attachmentRows.CountForNoteAsync(noteId, CancellationToken.None);
    }

    public Task NotifyAttachmentRemovedAsync(Guid attachmentId) =>
        View?.NotifyViewerAttachmentRemovedAsync(attachmentId) ?? Task.CompletedTask;

    /// <summary>A fresh viewer ViewModel. The window disposes whichever one it is showing.</summary>
    /// <remarks>One per open: a viewer holds a recording reader and a frame cache, too much to keep after it closes.</remarks>
    private ViewerWindowViewModel CreateViewer() =>
        new(_fileStore, _codec, _attachmentService, _thumbnails, Attachments.RefreshItemAsync, Attachments.EditViewedVideoAsync,
            Attachments.CopyMarkedUpImageAsync, Dialogs, Log);

    /// <summary>A fresh editor ViewModel for one recording. The window disposes it.</summary>
    internal VideoEditorViewModel CreateVideoEditor(
        Attachment source, Guid noteId, Func<Attachment, Task> onSaved, Func<IReadOnlyCollection<string>> existingNames) =>
        new(source, noteId, _recordingEdits, _codec, onSaved, existingNames, Dialogs, Log)
        {
            OpenSaved = saved => Attachments.OpenLinkedAttachmentAsync(saved.Id, null),
            RevealSaved = saved => _shell.TryRevealInFileManager(_fileStore.GetFullPath(saved.FileName)),
            Microphone = new FfmpegMicrophone(Mp4Exporter.FindFfmpeg, new FfmpegCapabilities(Log, TimeProvider.System), () => CaptureOptions.ChosenMicrophoneDevice, Log)
        };

    /// <summary>Puts the editor on screen; its window disposes it from then on.</summary>
    private async Task ShowVideoEditorAsync(VideoEditorViewModel editor)
    {
        var view = View;
        if (view == null)
        {
            editor.Dispose();
            return;
        }

        try
        {
            await view.ShowVideoEditorAsync(editor);
        }
        catch
        {
            editor.Dispose();
            throw;
        }
    }
}
