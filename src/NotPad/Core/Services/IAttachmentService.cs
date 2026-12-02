using NotPad.Core.Models;
using NotPad.Core.Recording;

namespace NotPad.Core.Services;

/// <summary>Adding, renaming, deleting and reconciling attachments.</summary>
/// <remarks>
/// <para>
/// <b>The file is always written before the row is inserted.</b> That ordering is what makes a
/// disk-full or a failed encode harmless: the staging write aborts, nothing lands in
/// <c>attachments/</c>, no row is created, and the database never refers to bytes that are not
/// there. The reverse order would produce a visible broken thumbnail on a note the user is
/// actively working on.
/// </para>
/// <para>
/// <b>Imports are validated by content, never by extension.</b> A file whose magic bytes
/// disagree with its name is rejected before a single byte is copied in, which is what stops a
/// renamed executable from ever reaching <c>attachments/</c> — where the shell-open command
/// would otherwise be willing to launch it.
/// </para>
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

    /// <summary>Changes the label only. The stored file keeps its machine-generated name.</summary>
    public Task RenameAsync(Guid attachmentId, string displayName, CancellationToken cancellationToken = default);

    /// <summary>Removes the row, then the file, then the cached thumbnail.</summary>
    public Task DeleteAsync(Guid attachmentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reconciles the data folder against the database at startup. Returns how many attachment
    /// files were quarantined.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three passes, all on a thread-pool thread: orphaned attachments are moved to quarantine,
    /// quarantined files older than the retention window are hard-deleted, and thumbnails whose
    /// attachment is gone are removed.
    /// </para>
    /// <para>
    /// <b>Nothing here deletes an attachment.</b> The guards live in
    /// <see cref="Storage.IAttachmentFileStore.SweepOrphans"/>, including the one that matters
    /// most: an empty keep-set alongside files on disk means the database is missing, replaced or
    /// brand new, and the sweep declines rather than treating the user's whole attachment history
    /// as garbage. That also makes it safe to call on the run after a corrupt database is moved
    /// aside, without the caller having to remember to skip it.
    /// </para>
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
