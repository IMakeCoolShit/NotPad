using Microsoft.EntityFrameworkCore;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers schema creation through the Entity Framework migrations, idempotency, and the foreign-key cascades.</summary>
/// <remarks>
/// <para>
/// <see cref="DatabaseMigrator.CreatedDatabaseThisRun"/> is what the startup orphan sweep keys off: on the run that creates the
/// database every attachment file looks orphaned, so a run on an existing database must never claim to have created it.
/// </para>
/// <para>
/// The cascade test deletes with <c>ExecuteDeleteAsync</c>, which sends one statement and loads nothing, so the child rows can
/// only disappear if SQLite itself enforces the foreign keys on that connection.
/// </para>
/// </remarks>
public sealed class DatabaseMigratorTests : IDisposable
{
    private readonly TestEnvironment _environment = new();
    private readonly DatabaseMigrator _migrator;

    public DatabaseMigratorTests()
    {
        _migrator = new DatabaseMigrator(_environment.ConnectionFactory, _environment.Log);
    }

    public void Dispose() => _environment.Dispose();

    [Fact]
    public async Task MigrateAsync_FreshDatabase_CreatesEveryTableAndReportsThatItCreatedItAsync()
    {
        await _migrator.MigrateAsync(CancellationToken.None);

        Assert.True(
            _migrator.CreatedDatabaseThisRun,
            "the run that creates the database is the run on which every attachment file looks orphaned");

        await using var context = _environment.ConnectionFactory.CreateContext();
        Assert.Equal(context.Database.GetMigrations(), await context.Database.GetAppliedMigrationsAsync(CancellationToken.None));

        // Every mapped table answers a query; one the migrations did not create fails with "no such table".
        Assert.Equal(0, await context.AppMeta.CountAsync(CancellationToken.None));
        Assert.Equal(0, await context.Notes.CountAsync(CancellationToken.None));
        Assert.Equal(0, await context.Attachments.CountAsync(CancellationToken.None));
        Assert.Equal(0, await context.QuickNotes.CountAsync(CancellationToken.None));
        Assert.Equal(0, await context.NoteVersions.CountAsync(CancellationToken.None));
        Assert.Equal(0, await context.SyncFiles.CountAsync(CancellationToken.None));
        Assert.Equal(0, await context.NoteFolders.CountAsync(CancellationToken.None));
    }

    [Fact]
    public async Task MigrateAsync_SecondRun_IsANoOpAndReportsAnExistingDatabaseAsync()
    {
        await _migrator.MigrateAsync(CancellationToken.None);
        var noteId = Guid.NewGuid();
        await _environment.InsertRowsAsync(CreateNoteWithChildren(noteId), CancellationToken.None);

        DatabaseMigrator second = new(_environment.ConnectionFactory, _environment.Log);
        await second.MigrateAsync(CancellationToken.None);

        Assert.False(second.CreatedDatabaseThisRun, "an existing database must never look new to the orphan sweep");

        await using var context = _environment.ConnectionFactory.CreateContext();
        Assert.Equal(context.Database.GetMigrations(), await context.Database.GetAppliedMigrationsAsync(CancellationToken.None));
        Assert.Equal(noteId, Assert.Single(await context.Notes.Select(note => note.Id).ToListAsync(CancellationToken.None)));
        Assert.Equal(noteId, Assert.Single(await context.Attachments.Select(row => row.NoteId).ToListAsync(CancellationToken.None)));
    }

    [Fact]
    public async Task MigrateAsync_DatabaseMigratedByANewerBuild_RefusesAsSchemaTooNewAndLeavesItInPlaceAsync()
    {
        const string futureMigration = "99991231235959_FromANewerBuild";
        await _migrator.MigrateAsync(CancellationToken.None);
        var noteId = Guid.NewGuid();
        await _environment.InsertRowsAsync(CreateNoteWithChildren(noteId), CancellationToken.None);
        await using (var setup = _environment.ConnectionFactory.CreateContext())
        {
            await setup.Database.ExecuteSqlRawAsync(
                "INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ({0}, '99.0.0')",
                [futureMigration],
                CancellationToken.None);
        }

        DatabaseMigrator older = new(_environment.ConnectionFactory, _environment.Log);
        var refused = await Assert.ThrowsAsync<DataStoreException>(() => older.MigrateAsync(CancellationToken.None));

        Assert.Equal(DataStoreFailure.SchemaTooNew, refused.Failure);
        Assert.True(File.Exists(_environment.Paths.DatabasePath), "a too-new database must never be moved aside as corrupt");
        await using var context = _environment.ConnectionFactory.CreateContext();
        Assert.Contains(futureMigration, await context.Database.GetAppliedMigrationsAsync(CancellationToken.None));
        Assert.Equal(noteId, Assert.Single(await context.Notes.Select(note => note.Id).ToListAsync(CancellationToken.None)));
    }

    [Fact]
    public async Task DeletingANote_CascadesToItsChildRowsAndKeepsItsSyncStateAsync()
    {
        await _migrator.MigrateAsync(CancellationToken.None);
        var doomed = Guid.NewGuid();
        var survivor = Guid.NewGuid();
        await _environment.InsertRowsAsync([.. CreateNoteWithChildren(doomed), .. CreateNoteWithChildren(survivor)], CancellationToken.None);

        await using var context = _environment.ConnectionFactory.CreateContext();
        Assert.Equal(1, await context.Notes.Where(note => note.Id == doomed).ExecuteDeleteAsync(CancellationToken.None));

        Assert.Equal(survivor, Assert.Single(await context.Notes.Select(note => note.Id).ToListAsync(CancellationToken.None)));
        Assert.Equal(survivor, Assert.Single(await context.Attachments.Select(row => row.NoteId).ToListAsync(CancellationToken.None)));
        Assert.Equal(survivor, Assert.Single(await context.QuickNotes.Select(row => row.NoteId).ToListAsync(CancellationToken.None)));
        Assert.Equal(survivor, Assert.Single(await context.NoteVersions.Select(row => row.NoteId).ToListAsync(CancellationToken.None)));

        // No foreign key on purpose: the row must outlive the note so its mirrored file can still be cleaned up.
        Assert.Equal(2, await context.SyncFiles.CountAsync(CancellationToken.None));
    }

    /// <summary>A note plus one row in every table that hangs off it.</summary>
    private static object[] CreateNoteWithChildren(Guid noteId)
    {
        var createdUtc = DateTime.UtcNow;
        var attachmentId = Guid.NewGuid();

        return
        [
            new NoteEntity { Id = noteId, Title = "parent", Content = "body", CreatedUtc = createdUtc, UpdatedUtc = createdUtc },
            new AttachmentEntity
            {
                Id = attachmentId,
                NoteId = noteId,
                Kind = (int)AttachmentKind.Image,
                DisplayName = "shot",
                FileName = $"{attachmentId:N}{AppConstants.PNG_EXTENSION}",
                ContentType = AppConstants.PNG_CONTENT_TYPE,
                ByteSize = 1,
                CreatedUtc = createdUtc
            },
            new QuickNoteEntity { Id = Guid.NewGuid(), NoteId = noteId, Text = "jot", CreatedUtc = createdUtc },
            new NoteVersionEntity
            {
                Id = Guid.NewGuid(),
                NoteId = noteId,
                Title = "parent",
                Content = "old",
                CharCount = 3,
                Reason = (int)NoteVersionReason.Autosave,
                CreatedUtc = createdUtc
            },
            new SyncFileEntity
            {
                NoteId = noteId,
                FolderKey = "k",
                RelativePath = $"{noteId:N}.md",
                PathKey = $"{noteId:N}.MD",
                SyncedHash = 1,
                SyncedUpdatedUtc = createdUtc,
                FileLength = 4,
                FileMtimeUtc = createdUtc
            }
        ];
    }
}
