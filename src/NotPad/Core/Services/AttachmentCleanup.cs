using NotPad.Core.Recording.Editing;
using NotPad.Core.Storage;

namespace NotPad.Core.Services;

/// <summary>Best-effort removal of an attachment's files after its row is already gone.</summary>
/// <remarks>
/// Every method logs and swallows file-system failures: the database has already committed, so a
/// leftover file is an orphan for the startup sweep, not a reason to fail the operation.
/// </remarks>
/// <param name="owner">Service name used as the log prefix.</param>
internal sealed class AttachmentCleanup(IAttachmentFileStore fileStore, IAppPaths paths, ILogSink log, string owner)
{
    /// <summary>Deletes a stored attachment file. Returns false when it had to be left behind.</summary>
    internal bool TryDeleteFile(string fileName)
    {
        try
        {
            fileStore.Delete(fileName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.Warn($"{owner} - attachment file left behind - FileName={fileName} Error={ex.GetType().Name}");
            return false;
        }
    }

    /// <summary>Deletes the preserved originals of an attachment.</summary>
    internal void TryDeleteOriginals(Guid attachmentId)
    {
        try
        {
            fileStore.DeleteOriginals(attachmentId);
        }
        catch (Exception ex) when (ExceptionFilters.IsFileAccessFailure(ex))
        {
            log.Warn($"{owner} - original left behind - AttachmentId={attachmentId} Error={ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Deletes the edit kept for a recording (its project, clips and voice takes): with the recording gone, nothing
    /// could open it again.
    /// </summary>
    internal void TryDeleteKeptEdit(Guid attachmentId) => new EditProjectStore(paths.RootDirectory, log).Forget(attachmentId);

    /// <summary>Deletes an attachment's cached thumbnail, which is regenerable.</summary>
    internal void TryDeleteThumbnail(Guid attachmentId)
    {
        try
        {
            File.Delete(paths.GetThumbnailPath(attachmentId));
        }
        catch (Exception ex) when (ExceptionFilters.IsFileAccessFailure(ex))
        {
            log.Warn($"{owner} - thumbnail left behind - AttachmentId={attachmentId} Error={ex.GetType().Name}");
        }
    }
}
