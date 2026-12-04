using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>Every statement the application runs against the <c>attachments</c> table.</summary>
/// <remarks>
/// <see cref="ListFileNamesForNoteAsync"/> captures file names before the rows are deleted, because after the cascade
/// nothing points at the files. <see cref="ListAllFileNamesAsync"/> lets startup reconcile the folder against the database.
/// </remarks>
internal interface IAttachmentRepository
{
    public Task<Attachment?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    public Task<IReadOnlyList<Attachment>> ListForNoteAsync(Guid noteId, CancellationToken cancellationToken = default);

    /// <summary>Stored file names for one note. Read before deleting, never after.</summary>
    public Task<IReadOnlyList<string>> ListFileNamesForNoteAsync(Guid noteId, CancellationToken cancellationToken = default);

    /// <summary>Every stored file name in the database. The keep-set for the orphan sweep.</summary>
    public Task<IReadOnlySet<string>> ListAllFileNamesAsync(CancellationToken cancellationToken = default);

    public Task<int> CountForNoteAsync(Guid noteId, CancellationToken cancellationToken = default);

    public Task InsertAsync(Attachment attachment, CancellationToken cancellationToken = default);

    /// <summary>Changes the user-facing label only. The stored file name never changes.</summary>
    public Task RenameAsync(Guid id, string displayName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Points the row at new bytes: file name, content type, size and dimensions. Clears the
    /// linked path, because edited bytes always live in the store.
    /// </summary>
    public Task UpdateImageAsync(
        Guid id, string fileName, string contentType, long byteSize, int? width, int? height, CancellationToken cancellationToken = default);

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    public Task DeleteForNoteAsync(Guid noteId, CancellationToken cancellationToken = default);
}
