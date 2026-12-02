using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>The <c>note_folders</c> table: flat, uniquely named (ignoring case) groups of notes.</summary>
internal interface INoteFolderRepository
{
    /// <summary>Every folder by name, ignoring case, with its note count; at most <see cref="AppConstants.MAX_FOLDERS"/>.</summary>
    public Task<IReadOnlyList<NoteFolder>> ListAsync(CancellationToken cancellationToken = default);

    public Task<NoteFolder?> GetAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a folder. <see cref="FolderWriteOutcome.NameTaken"/> when the name is in use in any case,
    /// <see cref="FolderWriteOutcome.LimitReached"/> at <see cref="AppConstants.MAX_FOLDERS"/>.
    /// </summary>
    public Task<FolderWriteOutcome> CreateAsync(Guid id, string name, DateTime nowUtc, CancellationToken cancellationToken = default);

    /// <summary>Renames a folder. <see cref="FolderWriteOutcome.Missing"/> or <see cref="FolderWriteOutcome.NameTaken"/> write nothing.</summary>
    public Task<FolderWriteOutcome> RenameAsync(Guid id, string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unfiles the folder's notes and deletes the folder, in one transaction. Never deletes a note. Returns how many
    /// notes were unfiled; a missing folder is 0.
    /// </summary>
    public Task<int> DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}