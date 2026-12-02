using NotPad.Core.Models;

namespace NotPad.ViewModels;

/// <summary>The three things the attachments panel needs the shell to do for it.</summary>
/// <remarks>
/// <para>
/// The panel takes screenshots, and a screenshot has to happen with the main window out of the
/// way and every pending edit already written — neither of which the panel owns. The alternative
/// to this seam was passing the shell ViewModel into the panel, which makes the two mutually
/// dependent and untestable in either direction.
/// </para>
/// <para>
/// It is a property on the panel rather than a constructor argument because the shell constructs
/// the panel, so it cannot hand itself over until it exists.
/// </para>
/// </remarks>
internal interface IShellHost
{
    /// <summary>True when a status message would be seen now. False while the shell is out of sight.</summary>
    /// <remarks>
    /// The panel's commands can be started by a system-wide chord while the user is in another
    /// application, and the status strip lives inside a window that is then minimised or behind
    /// something else. This is what lets one result be said once and another be left on screen for
    /// when the user looks.
    /// </remarks>
    public bool IsStatusVisibleToUser { get; }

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

    /// <summary>Puts the floating REC indicator on screen; its Stop button runs <paramref name="stopAsync"/>.</summary>
    public void ShowRecordingIndicator(Func<Task> stopAsync);

    /// <summary>Updates the pill's time and mode. UI thread only.</summary>
    public void UpdateRecordingIndicator(RecordingIndicatorState state);

    public void HideRecordingIndicator();

    /// <summary>Opens the viewer on one attachment, with its siblings for next/previous.</summary>
    /// <summary>Opens the viewer on one attachment; with <paramref name="startAnnotating"/> the arrow tool is already in hand.</summary>
    public Task OpenViewerAsync(
        IReadOnlyList<Attachment> attachments, Guid selectedId, bool startAnnotating = false, long? startPositionMs = null);

    /// <summary>Refreshes one note's attachment badge after an attachment was added or removed.</summary>
    /// <remarks>
    /// <para>
    /// Each row carries its note's attachment count, and that count comes from a query the panel
    /// does not run. Without this the badge keeps the number it had when the board was last built,
    /// and the delete-note confirmation then offers to remove attachments that are already gone.
    /// </para>
    /// <para>
    /// It names the note because only that note's count changed. Rebuilding the whole board re-ran
    /// a two-hundred-row query carrying a correlated per-row <c>COUNT(*)</c>, allocated two hundred
    /// row ViewModels and raised two hundred and one collection notifications — and lost the user's
    /// scroll position and selection — every time a screenshot was taken.
    /// </para>
    /// </remarks>
    public Task NotifyAttachmentsChangedAsync(Guid noteId);

    /// <summary>Tells an open viewer that one attachment no longer exists.</summary>
    /// <remarks>
    /// The viewer holds its own copy of the attachment list. Without this it goes on counting the
    /// deleted item in its "N of M" readout, keeps it reachable with the arrow keys, and keeps
    /// rendering it from a bitmap whose file has already been removed.
    /// </remarks>
    public Task NotifyAttachmentRemovedAsync(Guid attachmentId);
}
