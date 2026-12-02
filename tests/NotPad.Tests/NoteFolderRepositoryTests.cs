using System.Globalization;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;
using Xunit;

namespace NotPad.Tests;

/// <summary>The <c>note_folders</c> table and the folder side of <c>notes.folder_id</c>.</summary>
/// <remarks>
/// Guards the promises the folder UI leans on: names are unique ignoring case, the folder count is capped, and deleting
/// a folder never deletes, or changes, a note.
/// </remarks>
public sealed class NoteFolderRepositoryTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteFolderRepository _folders;
    private readonly NoteRepository _notes;

    public NoteFolderRepositoryTests()
    {
        _folders = new NoteFolderRepository(_environment.ConnectionFactory);
        _notes = new NoteRepository(_environment.ConnectionFactory);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CreateAsync_DuplicateNameDifferentCase_ReturnsNameTakenAsync()
    {
        Assert.Equal(FolderWriteOutcome.Applied, await CreateAsync(Guid.NewGuid(), "Work"));

        Assert.Equal(FolderWriteOutcome.NameTaken, await CreateAsync(Guid.NewGuid(), "WORK"));

        Assert.Single(await _folders.ListAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CreateAsync_AtLimit_ReturnsLimitReachedAsync()
    {
        var createdUtc = DateTime.UtcNow;
        await _environment.InsertRowsAsync(
            Enumerable.Range(0, AppConstants.MAX_FOLDERS)
                .Select(i => new NoteFolderEntity { Id = Guid.NewGuid(), Name = "f" + i.ToString(CultureInfo.InvariantCulture), CreatedUtc = createdUtc }),
            CancellationToken.None);

        Assert.Equal(FolderWriteOutcome.LimitReached, await CreateAsync(Guid.NewGuid(), "one too many"));
    }

    [Fact]
    public async Task ListAsync_OrdersByNameAndCountsNotesAsync()
    {
        var beta = Guid.NewGuid();
        var alpha = Guid.NewGuid();
        await CreateAsync(beta, "beta");
        await CreateAsync(alpha, "Alpha");
        await InsertNoteAsync(beta);
        await InsertNoteAsync(beta);
        await InsertNoteAsync(folderId: null);

        var folders = await _folders.ListAsync(CancellationToken.None);

        Assert.Equal(["Alpha", "beta"], folders.Select(f => f.Name));
        Assert.Equal([0, 2], folders.Select(f => f.NoteCount));
        Assert.Equal(beta, (await _folders.GetAsync(beta, CancellationToken.None))?.Id);
    }

    [Fact]
    public async Task RenameAsync_Missing_ReturnsMissingAsync() =>
        Assert.Equal(FolderWriteOutcome.Missing, await _folders.RenameAsync(Guid.NewGuid(), "x", CancellationToken.None));

    [Fact]
    public async Task RenameAsync_ToTakenName_ReturnsNameTakenAsync()
    {
        var work = Guid.NewGuid();
        await CreateAsync(work, "Work");
        await CreateAsync(Guid.NewGuid(), "Home");

        Assert.Equal(FolderWriteOutcome.NameTaken, await _folders.RenameAsync(work, "home", CancellationToken.None));
        Assert.Equal(FolderWriteOutcome.Applied, await _folders.RenameAsync(work, "WORK", CancellationToken.None));

        Assert.Equal("WORK", (await _folders.GetAsync(work, CancellationToken.None))?.Name);
    }

    [Fact]
    public async Task DeleteAsync_UnfilesNotesAndNeverDeletesThemAsync()
    {
        var folder = Guid.NewGuid();
        await CreateAsync(folder, "Work");
        var notes = new[] { await InsertNoteAsync(folder), await InsertNoteAsync(folder), await InsertNoteAsync(folder) };

        Assert.Equal(3, await _folders.DeleteAsync(folder, CancellationToken.None));

        Assert.Null(await _folders.GetAsync(folder, CancellationToken.None));
        Assert.Equal(3, await _notes.CountAsync(null, CancellationToken.None));
        foreach (var note in notes)
        {
            var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);
            Assert.NotNull(loaded);
            Assert.Null(loaded.FolderId);
            Assert.Equal(note.Content, loaded.Content);
            Assert.Equal(note.UpdatedUtc, loaded.UpdatedUtc);
        }
    }

    [Fact]
    public async Task DeleteAsync_Missing_ReturnsZeroAsync() =>
        Assert.Equal(0, await _folders.DeleteAsync(Guid.NewGuid(), CancellationToken.None));

    private Task<FolderWriteOutcome> CreateAsync(Guid id, string name) =>
        _folders.CreateAsync(id, name, DateTime.UtcNow, CancellationToken.None);

    private async Task<Note> InsertNoteAsync(Guid? folderId)
    {
        Note note = new()
        {
            Title = "n",
            Content = $"body {Guid.NewGuid():N}",
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow,
            FolderId = folderId
        };
        await _notes.InsertAsync(note, CancellationToken.None);
        return note;
    }
}