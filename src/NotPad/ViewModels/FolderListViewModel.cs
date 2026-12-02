using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Services;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The side panel's folder dropdown: "All notes", the folders, then "Unfiled".</summary>
/// <remarks>
/// <para>
/// The selection is the scope of the note list and of the tab strip.
/// </para>
/// <para>
/// <b>Deleting a folder never deletes a note.</b> Its notes move to Unfiled, and the confirmation says so.
/// </para>
/// <para>
/// <b>One wanted scope survives every rebuild.</b> Folder changes arrive from any thread and reload the list on the
/// UI thread; a rebuild selects <c>_wanted</c> (the user's choice, or the folder just created), so a reload racing an
/// explicit one cannot put the old selection back. <see cref="ScopeChanged"/> is raised only when the scope really
/// changed, never by the initial load.
/// </para>
/// </remarks>
internal sealed partial class FolderListViewModel(
    INoteFolderService folders,
    IDialogService dialogs,
    Action<string> showStatus,
    ILogSink log) : ViewModelBase(dialogs, log), IDisposable
{
    private const string NEW_FOLDER_TITLE = "New folder";
    private const string RENAME_FOLDER_TITLE = "Rename folder";
    private const string NAME_PROMPT = "Name";
    private const string DELETE_TITLE = "Delete folder?";
    private const string DELETE_MESSAGE_FORMAT = "Delete the folder \"{0}\"? Its {1} note(s) move to Unfiled. No note is deleted.";
    private const string DELETE_CONFIRM = "Delete folder";
    private const string DELETE_CANCEL = "Cancel";
    private const string DELETED_STATUS_FORMAT = "Folder deleted. {0} note(s) moved to Unfiled.";
    private const string WRITE_FAILED_STATUS = "That folder could not be saved.";
    private const string MOVE_FAILED_STATUS = "That note or folder no longer exists.";

    private bool _rebuilding;
    private bool _subscribed;

    /// <summary>Set once the first load is over: from then on every scope change is announced, even from no selection.</summary>
    private bool _announceScope;
    private bool _disposed;
    private int _generation;
    private NoteListScope _wanted = NoteListScope.All;

    /// <summary>Raised on the UI thread when the selected scope changes, by the user or because a folder went away.</summary>
    public event EventHandler? ScopeChanged;

    /// <summary>Raised after notes changed folder (a move or a folder delete): the note list must reload.</summary>
    public event EventHandler? NotesMoved;

    /// <summary>Raised on the UI thread after a reload added or removed a folder: a note's folder may have become listed, or stopped being.</summary>
    public event EventHandler? FoldersReloaded;

    /// <summary>The note the last <see cref="NotesMoved"/> was for when it was one move; null after a folder delete.</summary>
    public Guid? LastMovedNoteId { get; private set; }

    public ObservableCollection<FolderItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial FolderItemViewModel? Selected { get; set; }

    public NoteListScope Scope => Selected?.Scope ?? NoteListScope.All;

    /// <summary>True when the selection is a real folder: what Rename and Delete act on.</summary>
    public bool IsRealFolderSelected => Selected is { IsRealFolder: true };

    /// <summary>Where a note can be moved: every real folder, then "Unfiled" (<see cref="FolderItemViewModel.FolderId"/> null).</summary>
    [ObservableProperty]
    public partial IReadOnlyList<FolderItemViewModel> MoveTargets { get; private set; } = [];

    /// <summary>The newest rebuild, for tests and callers that need to await a reload.</summary>
    internal Task? PendingReload { get; private set; }

    /// <summary>Builds the rows and selects <paramref name="restore"/>, or "All notes" when that folder no longer exists.</summary>
    public async Task LoadAsync(NoteListScope restore)
    {
        if (!_subscribed)
        {
            _subscribed = true;
            folders.FoldersChanged += OnFoldersChanged;
        }

        try
        {
            await RebuildAsync(restore);
        }
        finally
        {
            // Also after a failed load: the shell then filters by All, so the reload that finally selects the
            // stored folder must say so.
            _announceScope = true;
        }
    }

    /// <summary>Files a note in a folder, or unfiles it with null. False (with a status) when the note or folder is gone.</summary>
    public async Task<bool> MoveNoteAsync(Guid noteId, Guid? folderId)
    {
        var moved = false;
        await ExecuteGuardedAsync(
            async () =>
            {
                moved = await folders.MoveNoteAsync(noteId, folderId);
                if (!moved)
                {
                    showStatus(MOVE_FAILED_STATUS);
                    return;
                }

                LastMovedNoteId = noteId;
                NotesMoved?.Invoke(this, EventArgs.Empty);
            },
            nameof(MoveNoteAsync));

        return moved;
    }

    /// <summary>Selects the row for <paramref name="scope"/> as a user's pick would (raising <see cref="ScopeChanged"/> when it changes); false when no row shows it.</summary>
    public bool SelectScope(NoteListScope scope)
    {
        var row = Items.FirstOrDefault(item => item.Matches(scope));
        if (row == null)
        {
            return false;
        }

        Selected = row;
        return true;
    }

    /// <summary>Whether <paramref name="scope"/> shows a note filed in <paramref name="folderId"/>. A folder no row lists counts as Unfiled, as on the board.</summary>
    public bool Shows(NoteListScope scope, Guid? folderId) => scope.Kind switch
    {
        NoteListScopeKind.Folder => folderId == scope.FolderId,
        NoteListScopeKind.Unfiled => folderId is not { } id || !IsKnownFolder(id),
        _ => true
    };

    /// <summary>The scope a note filed in <paramref name="folderId"/> belongs to: its folder, or Unfiled when it has none or the folder is not listed.</summary>
    public NoteListScope ScopeOf(Guid? folderId) =>
        folderId is { } id && IsKnownFolder(id) ? NoteListScope.InFolder(id) : NoteListScope.Unfiled;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_subscribed)
        {
            folders.FoldersChanged -= OnFoldersChanged;
        }
    }

    partial void OnSelectedChanged(FolderItemViewModel? value)
    {
        OnPropertyChanged(nameof(IsRealFolderSelected));
        if (_rebuilding)
        {
            return;
        }

        if (value == null)
        {
            // Only a rebuild clears the selection on purpose. A control writing null back would otherwise widen the
            // scope to All behind the tab strip's back, so the wanted row goes back, silently: the scope never changed.
            if (Items.FirstOrDefault(item => item.Matches(_wanted)) is { } wantedRow)
            {
                _rebuilding = true;
                try
                {
                    Selected = wantedRow;
                }
                finally
                {
                    _rebuilding = false;
                }
            }

            return;
        }

        _wanted = value.Scope;
        ScopeChanged?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private Task NewFolderAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var name = await Dialogs.PromptTextAsync(NEW_FOLDER_TITLE, NAME_PROMPT, string.Empty);
            var result = await WriteWithOneRetryAsync(name, NEW_FOLDER_TITLE, typed => folders.CreateAsync(typed));
            if (result?.Folder is { } created)
            {
                await RebuildAsync(NoteListScope.InFolder(created.Id));
            }
        },
        nameof(NewFolderAsync));

    [RelayCommand]
    private Task RenameFolderAsync(FolderItemViewModel? folder) => ExecuteGuardedAsync(
        async () =>
        {
            if (folder is not { IsRealFolder: true, FolderId: { } id })
            {
                return;
            }

            var name = await Dialogs.PromptTextAsync(RENAME_FOLDER_TITLE, NAME_PROMPT, folder.Name);
            var result = await WriteWithOneRetryAsync(name, RENAME_FOLDER_TITLE, typed => folders.RenameAsync(id, typed));
            if (result != null)
            {
                await RebuildAsync(_wanted);
            }
        },
        nameof(RenameFolderAsync));

    [RelayCommand]
    private Task DeleteFolderAsync(FolderItemViewModel? folder) => ExecuteGuardedAsync(
        async () =>
        {
            if (folder is not { IsRealFolder: true, FolderId: { } id })
            {
                return;
            }

            var message = string.Format(CultureInfo.CurrentCulture, DELETE_MESSAGE_FORMAT, folder.Name, folder.NoteCount ?? 0);
            if (!await Dialogs.ConfirmAsync(DELETE_TITLE, message, DELETE_CONFIRM, DELETE_CANCEL, destructive: true))
            {
                return;
            }

            var moved = await folders.DeleteAsync(id);
            Log.Info($"FolderListViewModel - folder deleted - FolderId={id} NotesMoved={moved}");

            await RebuildAsync(_wanted.FolderId == id ? NoteListScope.All : _wanted);
            LastMovedNoteId = null;
            NotesMoved?.Invoke(this, EventArgs.Empty);
            showStatus(string.Format(CultureInfo.CurrentCulture, DELETED_STATUS_FORMAT, moved));
        },
        nameof(DeleteFolderAsync));

    private bool IsKnownFolder(Guid id) => Items.Any(item => item.IsRealFolder && item.FolderId == id);

    /// <summary>Runs a create or rename; a refused name is reported and offered for correction once.</summary>
    /// <returns>The applied result, or null when cancelled or refused twice.</returns>
    private async Task<FolderResult?> WriteWithOneRetryAsync(string? name, string title, Func<string, Task<FolderResult>> write)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            var result = await write(name);
            if (result.Outcome == FolderWriteOutcome.Applied)
            {
                return result;
            }

            showStatus(result.Problem ?? WRITE_FAILED_STATUS);
            if (attempt == 0)
            {
                name = await Dialogs.PromptTextAsync(title, result.Problem ?? NAME_PROMPT, name);
            }
        }

        return null;
    }

    /// <summary>Re-reads the folders and selects <paramref name="wanted"/> (or "All notes"); a newer rebuild wins.</summary>
    private Task RebuildAsync(NoteListScope wanted)
    {
        _wanted = wanted;
        var reload = RebuildCoreAsync(++_generation);
        PendingReload = reload;
        return reload;
    }

    private async Task RebuildCoreAsync(int generation)
    {
        var listed = await folders.ListAsync();
        if (_disposed)
        {
            return;
        }

        if (generation != _generation)
        {
            // A newer rebuild started meanwhile and owns the result; finish when it does, so a caller awaiting this
            // one sees the list as it ends up.
            await (PendingReload ?? Task.CompletedTask);
            return;
        }

        var before = Scope;
        HashSet<Guid> foldersBefore = [.. Items.Where(item => item.IsRealFolder).Select(item => item.FolderId!.Value)];
        var foldersChanged = false;

        _rebuilding = true;
        try
        {
            List<FolderItemViewModel> real = [.. listed.Select(FolderItemViewModel.ForFolder)];
            foldersChanged = !foldersBefore.SetEquals(real.Select(item => item.FolderId!.Value));
            Items.Clear();
            Items.Add(FolderItemViewModel.AllNotes());
            foreach (var folder in real)
            {
                Items.Add(folder);
            }

            var unfiled = FolderItemViewModel.Unfiled();
            Items.Add(unfiled);
            MoveTargets = [.. real, unfiled];

            Selected = Items.FirstOrDefault(item => item.Matches(_wanted)) ?? Items[0];
            _wanted = Selected.Scope;
        }
        finally
        {
            _rebuilding = false;
        }

        if (!_announceScope)
        {
            return;
        }

        if (before != Scope)
        {
            ScopeChanged?.Invoke(this, EventArgs.Empty);
        }

        if (foldersChanged)
        {
            FoldersReloaded?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Any thread: counts or names changed somewhere, so reload on the UI thread keeping the selection.</summary>
    private void OnFoldersChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => _ = ReloadAfterChangeAsync());

    private async Task ReloadAfterChangeAsync()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            await RebuildAsync(_wanted);
        }
        catch (DataStoreException exception)
        {
            Log.Error($"FolderListViewModel - folder reload failed; the list keeps its last rows - Failure={exception.Failure}", exception);
        }
    }
}
