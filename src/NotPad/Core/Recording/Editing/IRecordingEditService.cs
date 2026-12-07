using NotPad.Core.Models;

namespace NotPad.Core.Recording.Editing;

/// <summary>Saves an edit as a new attachment beside the original, which is never touched.</summary>
internal interface IRecordingEditService
{
    /// <summary>Opens the attachment for the editor's preview. The caller disposes the result.</summary>
    /// <exception cref="RecordingEditException">The file is gone, or an MP4 needs ffmpeg that is not there.</exception>
    public Task<IVideoFrameSource> OpenPreviewAsync(Attachment attachment, CancellationToken cancellationToken);

    /// <summary>
    /// Reserves the name a save of <paramref name="originalDisplayName"/> goes under: free among
    /// <paramref name="existingNames"/> and every save still running. Dispose it when the save has ended.
    /// </summary>
    public EditedNameReservation ReserveEditedName(string originalDisplayName, IReadOnlyCollection<string> existingNames);

    /// <summary>Writes the edit, adds it to <paramref name="noteId"/> under <paramref name="displayName"/>, returns it.</summary>
    /// <exception cref="RecordingEditException">Nothing to save, ffmpeg missing for an MP4, or ffmpeg failed (message is user-facing).</exception>
    /// <exception cref="OperationCanceledException">Cancelled; nothing is left behind.</exception>
    public Task<Attachment> SaveAsync(
        Attachment source,
        EditDecisionList edits,
        Guid noteId,
        string displayName,
        IProgress<double>? progress,
        CancellationToken cancellationToken);
}
