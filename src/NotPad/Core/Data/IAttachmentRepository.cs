using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>Every statement the application runs against the <c>attachments</c> table.</summary>
/// <remarks>
/// <para>
/// The two file-name queries exist for the delete flow and the orphan sweep respectively, and
/// they are the reason those flows can be crash-safe.
/// <see cref="ListFileNamesForNoteAsync"/> captures the names <i>before</i> the rows are deleted,
/// because after the cascade there is no pointer left to the files.
/// <see cref="ListAllFileNamesAsync"/> is the other side of the same coin: it lets startup
/// reconcile the folder against the database and delete whatever the crash left behind.
/// </para>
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
