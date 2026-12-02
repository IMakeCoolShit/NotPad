using NotPad.Core.Models;

namespace NotPad.Core.Storage;

/// <summary>Where an attachment's bytes actually are: the store, or the file it links to.</summary>
/// <remarks>
/// Every reader goes through here so that a linked attachment behaves like a stored one
/// everywhere — thumbnails, the viewer, open-externally, reveal, copy — without each of those
/// sites having to remember the distinction.
/// </remarks>
internal static class AttachmentLocator
{
    public static string GetPath(IAttachmentFileStore store, Attachment attachment) =>
        attachment.LinkedPath ?? store.GetFullPath(attachment.FileName);

    public static bool Exists(IAttachmentFileStore store, Attachment attachment) =>
        attachment.LinkedPath == null ? store.Exists(attachment.FileName) : File.Exists(attachment.LinkedPath);

    public static Stream OpenRead(IAttachmentFileStore store, Attachment attachment) =>
        attachment.LinkedPath == null
            ? store.OpenRead(attachment.FileName)
            : new FileStream(attachment.LinkedPath, FileMode.Open, FileAccess.Read, FileShare.Read, AppConstants.FILE_STREAM_BUFFER_BYTES);
}
