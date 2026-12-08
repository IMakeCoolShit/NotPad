using NotPad.Core.Models;

namespace NotPad.ViewModels;

/// <summary>The three things the attachments panel needs the shell to do for it.</summary>
/// <remarks>
/// A seam so the panel does not depend on the shell ViewModel. It is a property on the panel, not a constructor
/// argument, because the shell constructs the panel.
/// </remarks>
internal interface IShellHost
{
    /// <summary>True when a status message would be seen now. False while the shell is out of sight.</summary>
    public bool IsStatusVisibleToUser { get; }

    /// <summary>True when the window would appear in a screenshot now: on screen and in front, or always on top.</summary>
    public bool IsWindowInTheShot { get; }

    /// <summary>Writes every tab's pending buffer to the database. Runs before any capture.</summary>
    public Task FlushPendingEditsAsync(CancellationToken cancellationToken = default);

    /// <summary>When no note is active, opens a new one in the folder being looked at, so a capture has somewhere to land.</summary>
    /// <remarks>
    /// A folder with no open tab has no active note, and that is an ordinary state now that the strip shows one folder's
    /// tabs. The welcome view it shows advertises the capture chords, so they create the note rather than refuse.
    /// </remarks>
    public Task OpenNoteForCaptureAsync(CancellationToken cancellationToken = default);

    /// <summary>Minimises the window if asked, and waits for the compositor to settle.</summary>
    /// <remarks>
    /// The wait is not optional. Without it the capture lands during the minimise animation and
    /// the screenshot is a picture of the application fading out.
    /// </remarks>
    public Task PrepareForCaptureAsync(bool hideWindow);

    /// <summary>Restores the window after a capture. Always called, including after a failure.</summary>
    public void FinishCapture();

    /// <summary>Shows the capture overlay and waits for a click (whole screen) or a drag (a region).</summary>
    public Task<RegionSelection> SelectCaptureRegionAsync();

    /// <summary>A capture backend that sees only NotPad's own windows, or null when there is no window to record.</summary>
    public Core.Capture.IScreenCaptureFactory? CreateAppWindowCapture() => null;

    /// <summary>Puts the floating REC indicator on screen; its Stop button runs <paramref name="stopAsync"/>.</summary>
    public void ShowRecordingIndicator(Func<Task> stopAsync);

    /// <summary>Updates the pill's time and mode. UI thread only.</summary>
    public void UpdateRecordingIndicator(RecordingIndicatorState state);

    public void HideRecordingIndicator();

    /// <summary>Opens the viewer on one attachment, with its siblings for next/previous.</summary>
    /// <summary>Opens the viewer on one attachment; with <paramref name="startAnnotating"/> the arrow tool is already in hand.</summary>
    public Task OpenViewerAsync(
        IReadOnlyList<Attachment> attachments, Guid selectedId, bool startAnnotating = false, long? startPositionMs = null);

    /// <summary>Opens the recording editor on <paramref name="source"/>.</summary>
    /// <param name="onSaved">Adds the saved edit's tile; the panel owns the tiles.</param>
    /// <param name="existingNames">The note's attachment names, so the edit gets one none of them has.</param>
    public Task OpenVideoEditorAsync(
        Attachment source, Guid noteId, Func<Attachment, Task> onSaved, Func<IReadOnlyCollection<string>> existingNames);

    /// <summary>Refreshes one note's attachment badge after an attachment was added or removed.</summary>
    /// <remarks>Names the note so only its row is refreshed, keeping the board's scroll position and selection.</remarks>
    public Task NotifyAttachmentsChangedAsync(Guid noteId);

    /// <summary>Tells an open viewer that one attachment no longer exists.</summary>
    /// <remarks>
    /// The viewer holds its own copy of the attachment list. Without this it goes on counting the
    /// deleted item in its "N of M" readout, keeps it reachable with the arrow keys, and keeps
    /// rendering it from a bitmap whose file has already been removed.
    /// </remarks>
    public Task NotifyAttachmentRemovedAsync(Guid attachmentId);
}
