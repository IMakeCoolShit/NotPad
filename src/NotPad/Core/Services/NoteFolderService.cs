using NotPad.Core.Data;
using NotPad.Core.Models;

namespace NotPad.Core.Services;

/// <summary>Validates folder names and raises <see cref="FoldersChanged"/> after every applied write.</summary>
/// <remarks>
/// <para>
/// <b>Folder names are never logged.</b> A folder name is the user's own words, like a note title; the log carries
/// ids and counts only.
/// </para>
/// <para>
/// Moving a note does not touch its <c>updated_utc</c> or body, so an open tab with unsaved edits sees no conflict.
/// </para>
/// </remarks>
internal sealed class NoteFolderService(INoteFolderRepository folders, INoteRepository notes, TimeProvider time, ILogSink log)
    : INoteFolderService
{
    private const string EMPTY_NAME_PROBLEM = "Enter a folder name.";
    private const string RESERVED_NAME_PROBLEM = "That name is reserved.";
    private const string CONTROL_CHARACTER_PROBLEM = "Folder names cannot contain control characters.";
    private const string NAME_TAKEN_PROBLEM = "A folder with that name already exists.";
    private const string CURRENT_DIRECTORY_NAME = ".";
    private const string PARENT_DIRECTORY_NAME = "..";

    private static readonly string _tooLongProblem =
        $"Folder names can be at most {AppConstants.MAX_FOLDER_NAME_LENGTH} characters.";

    private static readonly string _limitReachedProblem = $"You can have at most {AppConstants.MAX_FOLDERS} folders.";

    public event EventHandler? FoldersChanged;

    public Task<IReadOnlyList<NoteFolder>> ListAsync(CancellationToken cancellationToken = default) =>
        folders.ListAsync(cancellationToken);

    public async Task<FolderResult> CreateAsync(string name, CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        if (Validate(trimmed) is { } problem)
        {
            return new FolderResult(FolderWriteOutcome.Invalid, null, problem);
        }

        var id = Guid.NewGuid();
        var nowUtc = time.GetUtcNow().UtcDateTime;
        var outcome = await folders.CreateAsync(id, trimmed, nowUtc, cancellationToken);
        if (outcome != FolderWriteOutcome.Applied)
        {
            return new FolderResult(outcome, null, Describe(outcome));
        }

        log.Info($"NoteFolderService - folder created - FolderId={id}");
        RaiseFoldersChanged();
        return new FolderResult(outcome, new NoteFolder(id, trimmed, nowUtc, 0), null);
    }

    public async Task<FolderResult> RenameAsync(Guid id, string name, CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        if (Validate(trimmed) is { } problem)
        {
            return new FolderResult(FolderWriteOutcome.Invalid, null, problem);
        }

        var outcome = await folders.RenameAsync(id, trimmed, cancellationToken);
        if (outcome != FolderWriteOutcome.Applied)
        {
            return new FolderResult(outcome, null, Describe(outcome));
        }

        log.Info($"NoteFolderService - folder renamed - FolderId={id}");
        RaiseFoldersChanged();
        return new FolderResult(outcome, await folders.GetAsync(id, cancellationToken), null);
    }

    public async Task<int> DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var unfiled = await folders.DeleteAsync(id, cancellationToken);

        log.Info($"NoteFolderService - folder deleted - FolderId={id} NotesUnfiled={unfiled}");
        RaiseFoldersChanged();
        return unfiled;
    }

    public async Task<bool> MoveNoteAsync(Guid noteId, Guid? folderId, CancellationToken cancellationToken = default)
    {
        if (!await notes.SetFolderAsync(noteId, folderId, cancellationToken))
        {
            log.Warn($"NoteFolderService - note not moved, the note or folder is gone - NoteId={noteId} FolderId={folderId}");
            return false;
        }

        log.Info($"NoteFolderService - note moved - NoteId={noteId} FolderId={folderId}");
        RaiseFoldersChanged();
        return true;
    }

    /// <summary>Why a trimmed name cannot be a folder name, or null when it can.</summary>
    private static string? Validate(string trimmed)
    {
        if (trimmed.Length == 0)
        {
            return EMPTY_NAME_PROBLEM;
        }

        if (trimmed.Length > AppConstants.MAX_FOLDER_NAME_LENGTH)
        {
            return _tooLongProblem;
        }

        if (trimmed.Any(char.IsControl))
        {
            return CONTROL_CHARACTER_PROBLEM;
        }

        return trimmed is CURRENT_DIRECTORY_NAME or PARENT_DIRECTORY_NAME ? RESERVED_NAME_PROBLEM : null;
    }

    private static string? Describe(FolderWriteOutcome outcome) => outcome switch
    {
        FolderWriteOutcome.NameTaken => NAME_TAKEN_PROBLEM,
        FolderWriteOutcome.LimitReached => _limitReachedProblem,
        _ => null
    };

    private void RaiseFoldersChanged() => FoldersChanged?.Invoke(this, EventArgs.Empty);
}