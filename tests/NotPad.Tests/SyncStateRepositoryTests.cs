using NotPad.Core.Data;
using NotPad.Core.Models;
using Xunit;

namespace NotPad.Tests;

/// <summary>Folder sync's per-note state rows.</summary>
/// <remarks>
/// Guards that file-linked notes are never mirrored, that a deleted note's row survives (so its file can be cleaned
/// up), and that a mirrored path is unique per folder regardless of case.
/// </remarks>
public sealed class SyncStateRepositoryTests : IAsyncLifetime
{
    private const string FOLDER = "folder-a";

    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly SyncStateRepository _sync;

    public SyncStateRepositoryTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _sync = new SyncStateRepository(_environment.ConnectionFactory);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ListChangedNotesAsync_ExcludesLinkedNotesAndSyncedOnesAsync()
    {
        var fresh = await InsertAsync("fresh", linkedFilePath: null);
        var linked = await InsertAsync("linked", linkedFilePath: "/tmp/x.txt");
        var synced = await InsertAsync("synced", linkedFilePath: null);
        var changed = await InsertAsync("changed", linkedFilePath: null);
        await _sync.UpsertAsync(State(synced.Id, "synced.md", synced.UpdatedUtc), CancellationToken.None);
        await _sync.UpsertAsync(State(changed.Id, "changed.md", changed.UpdatedUtc.AddSeconds(-1)), CancellationToken.None);

        var candidates = await _sync.ListChangedNotesAsync(FOLDER, 50, CancellationToken.None);

        Assert.Equal(new HashSet<Guid> { fresh.Id, changed.Id }, candidates.Select(c => c.NoteId).ToHashSet());
        Assert.DoesNotContain(candidates, c => c.NoteId == linked.Id);
        Assert.True(candidates.Single(c => c.NoteId == changed.Id).HasState);
        Assert.False(candidates.Single(c => c.NoteId == fresh.Id).HasState);
    }

    [Fact]
    public async Task ListOrphansAsync_AfterNoteDelete_KeepsTheRowAsync()
    {
        var note = await InsertAsync("doomed", linkedFilePath: null);
        await _sync.UpsertAsync(State(note.Id, "doomed.md", note.UpdatedUtc), CancellationToken.None);

        await _notes.DeleteAsync(note.Id, CancellationToken.None);

        var orphan = Assert.Single(await _sync.ListOrphansAsync(FOLDER, 10, CancellationToken.None));
        Assert.Equal("doomed.md", orphan.RelativePath);
    }

    [Fact]
    public async Task Paths_AreUniquePerFolderIgnoringCaseAsync()
    {
        var first = Guid.NewGuid();
        await _sync.UpsertAsync(State(first, "Notes.md", DateTime.UtcNow), CancellationToken.None);

        Assert.True(await _sync.IsPathTakenAsync(FOLDER, "notes.MD", Guid.NewGuid(), CancellationToken.None));
        Assert.False(await _sync.IsPathTakenAsync(FOLDER, "notes.md", first, CancellationToken.None));
        Assert.False(await _sync.IsPathTakenAsync("other", "notes.md", Guid.NewGuid(), CancellationToken.None));
        await Assert.ThrowsAsync<DataStoreException>(() => _sync.UpsertAsync(State(Guid.NewGuid(), "NOTES.md", DateTime.UtcNow), CancellationToken.None));
    }

    [Fact]
    public async Task ListAfterWithNotesAsync_PagesByNoteIdAsync()
    {
        List<Note> notes = [];
        for (var index = 0; index < 3; index++)
        {
            var note = await InsertAsync($"note {index}", linkedFilePath: null);
            await _sync.UpsertAsync(State(note.Id, $"{note.Id:N}.md", note.UpdatedUtc), CancellationToken.None);
            notes.Add(note);
        }

        var orphan = Guid.NewGuid();
        await _sync.UpsertAsync(State(orphan, "orphan.md", DateTime.UtcNow), CancellationToken.None);
        await _sync.UpsertAsync(State(Guid.NewGuid(), "x.md", DateTime.UtcNow) with { FolderKey = "old" }, CancellationToken.None);

        var firstPage = await _sync.ListAfterWithNotesAsync(FOLDER, null, 2, CancellationToken.None);
        var secondPage = await _sync.ListAfterWithNotesAsync(FOLDER, firstPage[^1].State.NoteId, 2, CancellationToken.None);

        var expected = notes.OrderBy(n => n.Id.ToString("D"), StringComparer.Ordinal).ToList();
        var rows = firstPage.Concat(secondPage).ToList();
        Assert.Equal(expected.Select(n => n.Id), rows.Select(r => r.State.NoteId));
        Assert.Equal(expected.Select(n => n.Title), rows.Select(r => r.Title));
        Assert.All(rows, r => Assert.Null(r.FolderId));
    }

    [Fact]
    public async Task Paths_CollideUnderFullUnicodeCaseFoldingAsync()
    {
        await _sync.UpsertAsync(State(Guid.NewGuid(), "\u00DCber.md", DateTime.UtcNow), CancellationToken.None);

        Assert.True(await _sync.IsPathTakenAsync(FOLDER, "\u00FCber.md", Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task Rows_ArePerFolderSoSwitchingBackFindsThemAsync()
    {
        var note = Guid.NewGuid();
        await _sync.UpsertAsync(State(note, "a.md", DateTime.UtcNow), CancellationToken.None);
        await _sync.UpsertAsync(State(note, "b.md", DateTime.UtcNow) with { FolderKey = "other" }, CancellationToken.None);

        Assert.Equal("a.md", (await _sync.GetAsync(note, FOLDER, CancellationToken.None))?.RelativePath);
        Assert.Equal("b.md", (await _sync.GetAsync(note, "other", CancellationToken.None))?.RelativePath);

        await _sync.DeleteAsync(note, "other", CancellationToken.None);
        Assert.NotNull(await _sync.GetAsync(note, FOLDER, CancellationToken.None));
        Assert.Null(await _sync.GetAsync(note, "other", CancellationToken.None));
    }

    private static SyncFileState State(Guid noteId, string path, DateTime syncedUpdatedUtc) =>
        new(noteId, FOLDER, path, 42, syncedUpdatedUtc, 10, DateTime.UtcNow);

    private async Task<Note> InsertAsync(string title, string? linkedFilePath)
    {
        Note note = new()
        {
            Title = title,
            Content = title,
            LinkedFilePath = linkedFilePath,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };
        await _notes.InsertAsync(note, CancellationToken.None);
        return note;
    }
}
