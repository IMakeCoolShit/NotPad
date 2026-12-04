using NotPad.Core.Models;
using NotPad.Core.Recording;

namespace NotPad.Core.Services;

/// <summary>Adding, renaming, deleting and reconciling attachments.</summary>
/// <remarks>
/// The file is always written before the row is inserted, so a failed write leaves no row pointing at missing bytes.
/// Imports are validated by content (magic bytes), never by extension, so a renamed executable never reaches
/// <c>attachments/</c>.
/// </remarks>
internal interface IAttachmentService
{
    public Task<IReadOnlyList<Attachment>> ListAsync(Guid noteId, CancellationToken cancellationToken = default);

    /// <summary>Stores already-encoded image bytes: a screenshot, or a clipboard paste.</summary>
    /// <exception cref="InvalidOperationException">The bytes are not a recognised image format.</exception>
    public Task<Attachment> AddImageAsync(
        Guid noteId, string displayName, ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken = default);

    /// <summary>Copies a file from disk. Accepts images and existing <c>.nxrec</c> recordings.</summary>
    /// <exception cref="InvalidOperationException">Too large, unrecognised, or the content contradicts the extension.</exception>
    public Task<Attachment> ImportFileAsync(Guid noteId, string sourcePath, CancellationToken cancellationToken = default);

    /// <summary>Links a file in place: no bytes are copied, and the original is never deleted by this app.</summary>
    /// <exception cref="FileNotFoundException">There is no file at the path.</exception>
    public Task<Attachment> LinkFileAsync(Guid noteId, string sourcePath, CancellationToken cancellationToken = default);

    /// <summary>Creates the row for a recording whose bytes are already committed by the session.</summary>
    /// <remarks>
    /// Refuses a result that is not <see cref="RecordingResult.IsCommitted"/>, and refuses one
    /// whose note has been deleted since the recording started — with a message naming the file,
    /// because the bytes are kept in either case and the user needs to know they still have them.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Nothing was kept, the file is gone, or the note is.</exception>
    public Task<Attachment> AddRecordingAsync(
        Guid noteId, string displayName, RecordingResult result, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gives <paramref name="noteId"/> its own copy of an attachment from another note, with the same kind, type, size,
    /// dimensions and length, under a display name no attachment there has yet. A linked attachment is linked again; a
    /// stored one has its bytes copied. Returns the attachment itself when it already belongs to that note.
    /// </summary>
    /// <exception cref="InvalidOperationException">The attachment no longer exists.</exception>
    public Task<Attachment> CopyToNoteAsync(Guid attachmentId, Guid noteId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Changes the label only. The stored file keeps its machine-generated name. Returns the label as stored: trimmed and
    /// capped, which is the name links must use.
    /// </summary>
    public Task<string> RenameAsync(Guid attachmentId, string displayName, CancellationToken cancellationToken = default);

    /// <summary>Removes the row, then the file, then the cached thumbnail.</summary>
    public Task DeleteAsync(Guid attachmentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reconciles the data folder against the database at startup. Returns how many attachment
    /// files were quarantined.
    /// </summary>
    /// <remarks>
    /// Runs on the thread pool: moves orphans to quarantine, purges expired quarantine, and removes thumbnails whose
    /// attachment is gone. It never deletes an attachment; the guards (including declining on an empty keep-set) live in
    /// <see cref="Storage.IAttachmentFileStore.SweepOrphans"/>.
    /// </remarks>
    public Task<int> SweepOrphansAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces an image's bytes with an edited version. The first edit of a stored image keeps
    /// the untouched file aside so it can be restored; an edit of a linked file leaves the file at
    /// its path alone and brings the edited copy into the store.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not an image, or the bytes are not a picture.</exception>
    public Task<Attachment> ReplaceImageAsync(Guid attachmentId, ReadOnlyMemory<byte> imageBytes, CancellationToken cancellationToken = default);

    /// <summary>Puts the untouched bytes back and forgets the edited ones.</summary>
    /// <exception cref="InvalidOperationException">There is no original to restore.</exception>
    public Task<Attachment> RestoreOriginalImageAsync(Guid attachmentId, CancellationToken cancellationToken = default);

    public bool HasOriginalImage(Attachment attachment);
}
