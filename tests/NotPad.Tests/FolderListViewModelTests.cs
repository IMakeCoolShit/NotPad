using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The side panel's folder list over a real folder service: order, create/rename/delete, moves and scope events.</summary>
/// <remarks>Deleting a folder must never delete a note; these tests check the note survives and lands in Unfiled.</remarks>
public sealed class FolderListViewModelTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _noteRows;
    private readonly NoteService _notes;
    private readonly NoteFolderService _folders;
    private readonly ScriptedDialogs _dialogs = new();
    private readonly List<string> _statuses = [];

    public FolderListViewModelTests()
    {
        _noteRows = new NoteRepository(_environment.ConnectionFactory);
        _notes = TestNotes.CreateService(_environment);
        _folders = new NoteFolderService(new NoteFolderRepository(_environment.ConnectionFactory), _noteRows, TimeProvider.System, _environment.Log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public Task LoadAsync_OrdersAllFoldersUnfiledAsync() => RunOnUiAsync(async list =>
    {
        await CreateFolderAsync("beta");
        await CreateFolderAsync("Alpha");

        await list.LoadAsync(NoteListScope.All);

        Assert.Equal(["All notes", "Alpha", "beta", "Unfiled"], list.Items.Select(item => item.DisplayName));
        Assert.Equal(NoteListScopeKind.All, list.Selected!.Kind);
        Assert.Equal(["Alpha", "beta", "Unfiled"], list.MoveTargets.Select(item => item.DisplayName));
        Assert.Null(list.MoveTargets[^1].FolderId);
        Assert.False(list.Items[0].HasCount);
        Assert.Equal("0", list.Items[1].CountText);
    });

    [Fact]
    public Task LoadAsync_UnknownFolder_FallsBackToAllAsync() => RunOnUiAsync(async list =>
    {
        await list.LoadAsync(NoteListScope.InFolder(Guid.NewGuid()));

        Assert.Equal(NoteListScope.All, list.Scope);
    });

    [Fact]
    public Task NewFolder_DuplicateName_ShowsProblemAndRepromptsOnceAsync() => RunOnUiAsync(async list =>
    {
        await CreateFolderAsync("Work");
        await list.LoadAsync(NoteListScope.All);
        _dialogs.PromptAnswers.Enqueue("work");
        _dialogs.PromptAnswers.Enqueue("WORK");
        _dialogs.PromptAnswers.Enqueue("never asked");

        await list.NewFolderCommand.ExecuteAsync(null);

        Assert.Equal(2, _dialogs.Prompts.Count);
        Assert.Equal("work", _dialogs.Prompts[1].Initial);
        Assert.Equal(2, _statuses.Count);
        Assert.Single(await _folders.ListAsync(CancellationToken.None));
    });

    [Fact]
    public Task NewFolder_Applied_SelectsItAndRaisesScopeChangedAsync() => RunOnUiAsync(async list =>
    {
        await list.LoadAsync(NoteListScope.All);
        var changes = 0;
        list.ScopeChanged += (_, _) => changes++;
        _dialogs.PromptAnswers.Enqueue("Ideas");

        await list.NewFolderCommand.ExecuteAsync(null);

        Assert.Empty(_dialogs.Errors);
        Assert.Equal("Ideas", list.Selected!.Name);
        Assert.Equal(NoteListScopeKind.Folder, list.Scope.Kind);
        Assert.Equal(1, changes);
    });

    [Fact]
    public Task RenameFolder_PromptsWithTheNameAndKeepsTheSelectionAsync() => RunOnUiAsync(async list =>
    {
        var id = await CreateFolderAsync("Old");
        await list.LoadAsync(NoteListScope.InFolder(id));
        _dialogs.PromptAnswers.Enqueue("New");

        await list.RenameFolderCommand.ExecuteAsync(list.Selected);

        Assert.Equal("Old", _dialogs.Prompts.Single().Initial);
        Assert.Equal("New", list.Selected!.Name);
        Assert.Equal(id, list.Selected.FolderId);
    });

    [Fact]
    public Task DeleteFolder_ConfirmDeclined_DoesNothingAsync() => RunOnUiAsync(async list =>
    {
        var id = await CreateFolderAsync("Keep");
        await list.LoadAsync(NoteListScope.InFolder(id));
        _dialogs.ConfirmAnswer = false;

        await list.DeleteFolderCommand.ExecuteAsync(list.Selected);

        Assert.Single(_dialogs.Confirms);
        Assert.Single(await _folders.ListAsync(CancellationToken.None));
        Assert.Equal(id, list.Scope.FolderId);
    });

    [Fact]
    public Task DeleteFolder_Selected_FallsBackToAllAndRaisesNotesMovedAsync() => RunOnUiAsync(async list =>
    {
        var id = await CreateFolderAsync("Doomed");
        var note = await _notes.CreateWithContentAsync("Survivor", "body", openTab: false, CancellationToken.None);
        await _folders.MoveNoteAsync(note.Id, id, CancellationToken.None);
        await list.LoadAsync(NoteListScope.InFolder(id));
        _dialogs.ConfirmAnswer = true;
        var moved = 0;
        var scopeChanges = 0;
        list.NotesMoved += (_, _) => moved++;
        list.ScopeChanged += (_, _) => scopeChanges++;

        await list.DeleteFolderCommand.ExecuteAsync(list.Selected);

        Assert.Empty(_dialogs.Errors);
        Assert.Contains("1 note(s) move to Unfiled", _dialogs.Confirms.Single(), StringComparison.Ordinal);
        Assert.Equal(NoteListScope.All, list.Scope);
        Assert.Equal(1, moved);
        Assert.Equal(1, scopeChanges);
        Assert.Equal("Folder deleted. 1 note(s) moved to Unfiled.", _statuses.Single());
        var survivor = await _noteRows.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(survivor);
        Assert.Null(survivor.FolderId);
    });

    [Fact]
    public Task MoveNote_RaisesNotesMovedAsync() => RunOnUiAsync(async list =>
    {
        var id = await CreateFolderAsync("Target");
        var note = await _notes.CreateWithContentAsync("Mover", "body", openTab: false, CancellationToken.None);
        await list.LoadAsync(NoteListScope.All);
        var moved = 0;
        list.NotesMoved += (_, _) => moved++;

        Assert.True(await list.MoveNoteAsync(note.Id, id));
        Assert.False(await list.MoveNoteAsync(note.Id, Guid.NewGuid()));

        Assert.Equal(1, moved);
        Assert.Single(_statuses);
        Assert.Equal(id, (await _noteRows.GetAsync(note.Id, CancellationToken.None))!.FolderId);
    });

    [Fact]
    public Task SelectingFolder_RaisesScopeChangedOnceAsync() => RunOnUiAsync(async list =>
    {
        await CreateFolderAsync("Work");
        await list.LoadAsync(NoteListScope.All);
        var changes = 0;
        list.ScopeChanged += (_, _) => changes++;

        list.Selected = list.Items[1];
        await HeadlessShell.PumpAsync(100);

        Assert.Equal(1, changes);
        Assert.Equal(NoteListScopeKind.Folder, list.Scope.Kind);
    });

    [Fact]
    public Task FoldersChangedFromOtherThread_ReloadsKeepingSelectionAsync() => RunOnUiAsync(async list =>
    {
        var work = await CreateFolderAsync("Work");
        var other = await CreateFolderAsync("Other");
        await list.LoadAsync(NoteListScope.InFolder(work));
        var changes = 0;
        list.ScopeChanged += (_, _) => changes++;

        await Task.Run(() => _folders.RenameAsync(other, "Zebra", CancellationToken.None));
        await HeadlessShell.SettleUntilAsync(() => list.Items.Any(item => item.Name == "Zebra"));

        Assert.Equal(work, list.Selected!.FolderId);
        Assert.Equal(0, changes);
    });

    [Fact]
    public Task SelectScope_KnownFolder_SelectsItAndRaisesScopeChangedOnceAsync() => RunOnUiAsync(async list =>
    {
        var work = await CreateFolderAsync("Work");
        await list.LoadAsync(NoteListScope.All);
        var changes = 0;
        list.ScopeChanged += (_, _) => changes++;

        var selected = list.SelectScope(NoteListScope.InFolder(work));

        Assert.True(selected);
        Assert.Equal(1, changes);
        Assert.Equal(NoteListScope.InFolder(work), list.Scope);
    });

    [Fact]
    public Task SelectScope_UnknownFolder_ReturnsFalseAndKeepsTheSelectionAsync() => RunOnUiAsync(async list =>
    {
        var work = await CreateFolderAsync("Work");
        await list.LoadAsync(NoteListScope.InFolder(work));
        var changes = 0;
        list.ScopeChanged += (_, _) => changes++;

        var selected = list.SelectScope(NoteListScope.InFolder(Guid.NewGuid()));

        Assert.False(selected);
        Assert.Equal(0, changes);
        Assert.Equal(NoteListScope.InFolder(work), list.Scope);
    });

    [Fact]
    public Task Shows_UnfiledScope_IncludesUnlistedFolderIdsAsync() => RunOnUiAsync(async list =>
    {
        var work = await CreateFolderAsync("Work");
        var unlisted = Guid.NewGuid();

        await list.LoadAsync(NoteListScope.All);

        Assert.True(list.Shows(NoteListScope.Unfiled, null));
        Assert.False(list.Shows(NoteListScope.Unfiled, work));
        Assert.True(list.Shows(NoteListScope.Unfiled, unlisted));
        Assert.True(list.Shows(NoteListScope.InFolder(work), work));
        Assert.False(list.Shows(NoteListScope.InFolder(work), null));
        Assert.False(list.Shows(NoteListScope.InFolder(work), unlisted));
        Assert.True(list.Shows(NoteListScope.All, null));
        Assert.True(list.Shows(NoteListScope.All, work));
        Assert.True(list.Shows(NoteListScope.All, unlisted));
    });

    [Fact]
    public Task ScopeOf_UnlistedFolder_IsUnfiledAsync() => RunOnUiAsync(async list =>
    {
        var work = await CreateFolderAsync("Work");

        await list.LoadAsync(NoteListScope.All);

        Assert.Equal(NoteListScope.InFolder(work), list.ScopeOf(work));
        Assert.Equal(NoteListScope.Unfiled, list.ScopeOf(null));
        Assert.Equal(NoteListScope.Unfiled, list.ScopeOf(Guid.NewGuid()));
    });

    [Fact]
    public Task IsRealFolderSelected_FollowsTheSelectionAsync() => RunOnUiAsync(async list =>
    {
        var work = await CreateFolderAsync("Work");
        await list.LoadAsync(NoteListScope.All);
        var raised = 0;
        list.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(FolderListViewModel.IsRealFolderSelected))
            {
                raised++;
            }
        };

        Assert.False(list.IsRealFolderSelected);

        list.SelectScope(NoteListScope.InFolder(work));
        Assert.True(list.IsRealFolderSelected);

        list.SelectScope(NoteListScope.Unfiled);
        Assert.False(list.IsRealFolderSelected);
        Assert.Equal(2, raised);
    });

    [Fact]
    public Task SelectedSetToNull_OutsideARebuild_PutsTheWantedRowBackAsync() => RunOnUiAsync(async list =>
    {
        var work = await CreateFolderAsync("Work");
        await list.LoadAsync(NoteListScope.InFolder(work));
        var changes = 0;
        list.ScopeChanged += (_, _) => changes++;

        list.Selected = null;

        Assert.Equal(work, list.Selected?.FolderId);
        Assert.Equal(NoteListScope.InFolder(work), list.Scope);
        Assert.Equal(0, changes);
    });

    [Fact]
    public Task FailedFirstLoad_TheReloadThatSelectsTheStoredFolder_RaisesScopeChangedAsync() =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                var work = await CreateFolderAsync("Work");
                FailFirstListFolderService flaky = new(_folders);
                using FolderListViewModel list = new(flaky, _dialogs, _statuses.Add, _environment.Log);
                var changes = 0;
                list.ScopeChanged += (_, _) => changes++;

                await Assert.ThrowsAsync<DataStoreException>(() => list.LoadAsync(NoteListScope.InFolder(work)));
                Assert.Equal(NoteListScope.All, list.Scope);

                await Task.Run(() => _folders.CreateAsync("Other", CancellationToken.None));
                await HeadlessShell.SettleUntilAsync(() => list.Items.Count > 0);

                Assert.Equal(NoteListScope.InFolder(work), list.Scope);
                Assert.Equal(1, changes);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task FoldersReloaded_RaisedWhenAFolderIsAddedNotWhenRenamedAsync() => RunOnUiAsync(async list =>
    {
        var work = await CreateFolderAsync("Work");
        await list.LoadAsync(NoteListScope.All);
        var reloads = 0;
        list.FoldersReloaded += (_, _) => reloads++;

        await Task.Run(() => _folders.RenameAsync(work, "Job", CancellationToken.None));
        await HeadlessShell.SettleUntilAsync(() => list.Items.Any(item => item.Name == "Job"));
        Assert.Equal(0, reloads);

        await Task.Run(() => _folders.CreateAsync("Home", CancellationToken.None));
        await HeadlessShell.SettleUntilAsync(() => list.Items.Any(item => item.Name == "Home"));
        Assert.Equal(1, reloads);
    });

    [Fact]
    public Task MoveNote_RecordsTheMovedNoteAsync() => RunOnUiAsync(async list =>
    {
        var work = await CreateFolderAsync("Work");
        var note = await _notes.CreateAsync(cancellationToken: CancellationToken.None);
        await list.LoadAsync(NoteListScope.All);

        Assert.True(await list.MoveNoteAsync(note.Id, work));

        Assert.Equal(note.Id, list.LastMovedNoteId);
    });

    private async Task<Guid> CreateFolderAsync(string name) => (await _folders.CreateAsync(name, CancellationToken.None)).Folder!.Id;

    /// <summary>The real folder service whose first list fails, as a busy database at startup would.</summary>
    private sealed class FailFirstListFolderService(INoteFolderService inner) : INoteFolderService
    {
        private bool _failed;

        public event EventHandler? FoldersChanged
        {
            add => inner.FoldersChanged += value;
            remove => inner.FoldersChanged -= value;
        }

        public Task<IReadOnlyList<NoteFolder>> ListAsync(CancellationToken cancellationToken = default)
        {
            if (!_failed)
            {
                _failed = true;
                throw new DataStoreException(DataStoreFailure.Locked, "database is locked (simulated)");
            }

            return inner.ListAsync(cancellationToken);
        }

        public Task<FolderResult> CreateAsync(string name, CancellationToken cancellationToken = default) =>
            inner.CreateAsync(name, cancellationToken);

        public Task<FolderResult> RenameAsync(Guid id, string name, CancellationToken cancellationToken = default) =>
            inner.RenameAsync(id, name, cancellationToken);

        public Task<int> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            inner.DeleteAsync(id, cancellationToken);

        public Task<bool> MoveNoteAsync(Guid noteId, Guid? folderId, CancellationToken cancellationToken = default) =>
            inner.MoveNoteAsync(noteId, folderId, cancellationToken);
    }

    private Task RunOnUiAsync(Func<FolderListViewModel, Task> body) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                using FolderListViewModel list = new(_folders, _dialogs, _statuses.Add, _environment.Log);
                await body(list);
                return true;
            },
            CancellationToken.None);
}