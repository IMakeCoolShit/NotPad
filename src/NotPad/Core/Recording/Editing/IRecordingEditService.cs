using NotPad.Core.Models;

namespace NotPad.Core.Recording.Editing;

/// <summary>Saves an edit as a new attachment beside the original, which is never touched.</summary>
internal interface IRecordingEditService
{
    /// <summary>True when the attachment is a recording this build can edit (a .nxrec, or an MP4 with ffmpeg present).</summary>
    public bool CanEdit(Attachment attachment, bool ffmpegAvailable);

    /// <summary>Opens the attachment for the editor's preview. The caller disposes the result.</summary>
    /// <exception cref="InvalidOperationException">The file is gone, or an MP4 needs ffmpeg that is not there.</exception>
    public Task<IVideoFrameSource> OpenPreviewAsync(Attachment attachment, CancellationToken cancellationToken);

    /// <summary>Writes the edit, adds it to <paramref name="noteId"/> under <paramref name="displayName"/>, returns it.</summary>
    /// <exception cref="InvalidOperationException">Nothing to save, ffmpeg missing for an MP4, or ffmpeg failed (message is user-facing).</exception>
    /// <exception cref="OperationCanceledException">Cancelled; nothing is left behind.</exception>
    public Task<Attachment> SaveAsync(
        Attachment source,
        EditDecisionList edits,
        Guid noteId,
        string displayName,
        IProgress<double>? progress,
        CancellationToken cancellationToken);
}
