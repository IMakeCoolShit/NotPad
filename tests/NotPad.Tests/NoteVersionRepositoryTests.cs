using System.Globalization;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;
using Xunit;

namespace NotPad.Tests;

/// <summary>The version-history retention pass.</summary>
/// <remarks>Guards that pruning never takes a note below its kept minimum and that one statement stays bounded.</remarks>
public sealed class NoteVersionRepositoryTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly NoteVersionRepository _versions;

    public NoteVersionRepositoryTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _versions = new NoteVersionRepository(_environment.ConnectionFactory);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task PruneAsync_KeepsTheNewestPerNoteAsync()
    {
        var start = DateTime.UtcNow.AddDays(-400);
        var busy = await InsertNoteWithVersionsAsync(5, start);
        var quiet = await InsertNoteWithVersionsAsync(2, start);

        var deleted = await _versions.PruneAsync(DateTime.UtcNow, 3, 100, CancellationToken.None);

        Assert.Equal(2, deleted);
        Assert.Equal(3, (await _versions.ListAsync(busy, 50, CancellationToken.None)).Count);
        Assert.Equal(2, (await _versions.ListAsync(quiet, 50, CancellationToken.None)).Count);
        Assert.Equal(start.AddMinutes(4), (await _versions.ListAsync(busy, 50, CancellationToken.None))[0].CreatedUtc);
    }

    [Fact]
    public async Task PruneAsync_RespectsMaxRowsAndTheAgeCutoffAsync()
    {
        var start = DateTime.UtcNow.AddDays(-400);
        var note = await InsertNoteWithVersionsAsync(6, start);

        var first = await _versions.PruneAsync(DateTime.UtcNow, 1, 2, CancellationToken.None);
        var none = await _versions.PruneAsync(start, 1, 100, CancellationToken.None);

        Assert.Equal(2, first);
        Assert.Equal(0, none);
        Assert.Equal(4, (await _versions.ListAsync(note, 50, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task GetAsync_ReturnsTheTextAsync()
    {
        var note = await InsertNoteWithVersionsAsync(1, DateTime.UtcNow);
        var summary = Assert.Single(await _versions.ListAsync(note, 50, CancellationToken.None));

        var version = await _versions.GetAsync(summary.Id, CancellationToken.None);

        Assert.NotNull(version);
        Assert.Equal("v0", version.Content);
        Assert.Equal(NoteVersionReason.BeforeRestore, version.Reason);
    }

    /// <summary>Writes versions directly: the repository under test never inserts, and going through saves would need a clock.</summary>
    private async Task<Guid> InsertNoteWithVersionsAsync(int count, DateTime start)
    {
        Note note = new() { Title = "n", Content = string.Empty, CreatedUtc = start, UpdatedUtc = start };
        await _notes.InsertAsync(note, CancellationToken.None);

        await _environment.InsertRowsAsync(
            Enumerable.Range(0, count).Select(i => new NoteVersionEntity
            {
                Id = Guid.NewGuid(),
                NoteId = note.Id,
                Title = "n",
                Content = string.Create(CultureInfo.InvariantCulture, $"v{i}"),
                CharCount = 2,
                Reason = (int)NoteVersionReason.BeforeRestore,
                CreatedUtc = start.AddMinutes(i)
            }),
            CancellationToken.None);

        return note.Id;
    }
}
