using NotPad.Core.Models;

namespace NotPad.Core.Services;

/// <summary>Note folders: one level, flat, uniquely named ignoring case. A note is unfiled or in exactly one.</summary>
internal interface INoteFolderService
{
    /// <summary>Raised after any applied create, rename, delete or note move, on whichever thread did it.</summary>
    public event EventHandler? FoldersChanged;

    /// <summary>Every folder by name, with note counts, capped at <see cref="AppConstants.MAX_FOLDERS"/>.</summary>
    public Task<IReadOnlyList<NoteFolder>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>Trims and validates the name, then adds the folder. A rejected name says why in <see cref="FolderResult.Problem"/>.</summary>
    public Task<FolderResult> CreateAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Trims and validates the name, then renames the folder. Notes stay where they are.</summary>
    public Task<FolderResult> RenameAsync(Guid id, string name, CancellationToken cancellationToken = default);

    /// <summary>Deletes the folder and moves its notes to Unfiled; never deletes a note. Returns the notes moved.</summary>
    public Task<int> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Files a note in a folder, or unfiles it with null. False when the note or the folder does not exist.</summary>
    public Task<bool> MoveNoteAsync(Guid noteId, Guid? folderId, CancellationToken cancellationToken = default);
}