using Microsoft.Data.Sqlite;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers CRUD, list ordering, and the foreign-key cascade.</summary>
/// <remarks>
/// <para>
/// <b><c>DeleteANote_CascadesTheAttachmentRows</c> is the regression test for the single most
/// common SQLite bug there is.</b> <c>foreign_keys</c> defaults to OFF and is scoped to a
/// connection, so <c>ON DELETE CASCADE</c> in the schema does nothing unless every connection turns
/// it on. When it silently does nothing, deleting a note leaves attachment rows pointing at
/// files the orphan sweep then deletes, and the user gets broken tiles attached to a note that
/// no longer exists. Nothing else in the test suite would notice.
/// </para>
/// <para>
/// <c>InsertAsync_DuplicateFileName_IsRejected</c> pins the UNIQUE constraint, which is what
/// makes the file store and the database a one-to-one mapping and therefore what makes the
/// orphan sweep safe to run.
/// </para>
/// </remarks>
public sealed class AttachmentRepositoryTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly AttachmentRepository _attachments;

    public AttachmentRepositoryTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _attachments = new AttachmentRepository(_environment.ConnectionFactory);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task InsertAsync_ThenGetAsync_RoundTripsEveryColumnAsync()
    {
        var noteId = await InsertNoteAsync();
        var attachment = CreateAttachment(noteId, AttachmentKind.Recording);
        attachment.Width = 1920;
        attachment.Height = 1080;
        attachment.DurationMs = 7500;
        attachment.ByteSize = 4096;

        await _attachments.InsertAsync(attachment, CancellationToken.None);

        var loaded = await _attachments.GetAsync(attachment.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(noteId, loaded.NoteId);
        Assert.Equal(AttachmentKind.Recording, loaded.Kind);
        Assert.Equal(attachment.DisplayName, loaded.DisplayName);
        Assert.Equal(attachment.FileName, loaded.FileName);
        Assert.Equal(attachment.ContentType, loaded.ContentType);
        Assert.Equal(4096, loaded.ByteSize);
        Assert.Equal(1920, loaded.Width);
        Assert.Equal(1080, loaded.Height);
        Assert.Equal(7500, loaded.DurationMs);
        Assert.Equal(0, loaded.SortOrder);
        Assert.True(attachment.SortOrder == 0, "the insert assigns the order and tells the caller what it got");
    }

    [Fact]
    public async Task InsertAsync_ImageWithoutDimensions_StoresSqlNullsAsync()
    {
        var noteId = await InsertNoteAsync();
        var attachment = CreateAttachment(noteId, AttachmentKind.Image);

        await _attachments.InsertAsync(attachment, CancellationToken.None);

        var loaded = await _attachments.GetAsync(attachment.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Null(loaded.Width);
        Assert.Null(loaded.Height);
        Assert.Null(loaded.DurationMs);
    }

    [Fact]
    public async Task GetAsync_UnknownId_ReturnsNullAsync()
    {
        Assert.Null(await _attachments.GetAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task InsertAsync_UnknownNoteId_IsRejectedByTheForeignKeyAsync()
    {
        var attachment = CreateAttachment(Guid.NewGuid(), AttachmentKind.Image);

        var exception = await Assert.ThrowsAsync<DataStoreException>(
            () => _attachments.InsertAsync(attachment, CancellationToken.None));

        Assert.NotNull(exception.InnerException);
        Assert.IsType<SqliteException>(exception.InnerException);
    }

    [Fact]
    public async Task InsertAsync_DuplicateFileName_IsRejectedAsync()
    {
        var noteId = await InsertNoteAsync();
        var first = CreateAttachment(noteId, AttachmentKind.Image);
        var second = CreateAttachment(noteId, AttachmentKind.Image);
        second.FileName = first.FileName;

        await _attachments.InsertAsync(first, CancellationToken.None);

        await Assert.ThrowsAsync<DataStoreException>(() => _attachments.InsertAsync(second, CancellationToken.None));
    }

    [Fact]
    public async Task ListForNoteAsync_OrdersBySortOrderThenCreatedAsync()
    {
        var noteId = await InsertNoteAsync();

        var first = CreateAttachment(noteId, AttachmentKind.Image);
        first.DisplayName = "first";

        var second = CreateAttachment(noteId, AttachmentKind.Image);
        second.DisplayName = "second";

        var third = CreateAttachment(noteId, AttachmentKind.Image);
        third.DisplayName = "third";

        await _attachments.InsertAsync(first, CancellationToken.None);
        await _attachments.InsertAsync(second, CancellationToken.None);
        await _attachments.InsertAsync(third, CancellationToken.None);

        var listed = await _attachments.ListForNoteAsync(noteId, CancellationToken.None);

        Assert.Equal([0, 1, 2], listed.Select(attachment => attachment.SortOrder));
        Assert.Equal(["first", "second", "third"], listed.Select(attachment => attachment.DisplayName));
    }

    [Fact]
    public async Task ListForNoteAsync_OtherNotesAttachments_AreNotIncludedAsync()
    {
        var mine = await InsertNoteAsync();
        var theirs = await InsertNoteAsync();

        await _attachments.InsertAsync(CreateAttachment(mine, AttachmentKind.Image), CancellationToken.None);
        await _attachments.InsertAsync(CreateAttachment(theirs, AttachmentKind.Image), CancellationToken.None);

        Assert.Single(await _attachments.ListForNoteAsync(mine, CancellationToken.None));
        Assert.Equal(1, await _attachments.CountForNoteAsync(mine, CancellationToken.None));
    }

    [Fact]
    public async Task ListFileNamesForNoteAsync_ReturnsExactlyThatNotesFilesAsync()
    {
        var mine = await InsertNoteAsync();
        var theirs = await InsertNoteAsync();

        var first = CreateAttachment(mine, AttachmentKind.Image);
        var second = CreateAttachment(mine, AttachmentKind.Recording);
        var other = CreateAttachment(theirs, AttachmentKind.Image);

        await _attachments.InsertAsync(first, CancellationToken.None);
        await _attachments.InsertAsync(second, CancellationToken.None);
        await _attachments.InsertAsync(other, CancellationToken.None);

        var fileNames = await _attachments.ListFileNamesForNoteAsync(mine, CancellationToken.None);

        Assert.Equal(2, fileNames.Count);
        Assert.Contains(first.FileName, fileNames);
        Assert.Contains(second.FileName, fileNames);
        Assert.DoesNotContain(other.FileName, fileNames);
    }

    [Fact]
    public async Task ListAllFileNamesAsync_ReturnsEveryRowsFileNameAsync()
    {
        var mine = await InsertNoteAsync();
        var theirs = await InsertNoteAsync();

        var first = CreateAttachment(mine, AttachmentKind.Image);
        var other = CreateAttachment(theirs, AttachmentKind.Image);

        await _attachments.InsertAsync(first, CancellationToken.None);
        await _attachments.InsertAsync(other, CancellationToken.None);

        var fileNames = await _attachments.ListAllFileNamesAsync(CancellationToken.None);

        Assert.Equal(2, fileNames.Count);
        Assert.Contains(first.FileName, fileNames);
        Assert.Contains(other.FileName, fileNames);
    }

    [Fact]
    public async Task RenameAsync_ChangesTheLabelAndLeavesTheFileNameAloneAsync()
    {
        var noteId = await InsertNoteAsync();
        var attachment = CreateAttachment(noteId, AttachmentKind.Image);
        await _attachments.InsertAsync(attachment, CancellationToken.None);

        await _attachments.RenameAsync(attachment.Id, "renamed by the user", CancellationToken.None);

        var loaded = await _attachments.GetAsync(attachment.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal("renamed by the user", loaded.DisplayName);
        Assert.Equal(attachment.FileName, loaded.FileName);
    }

    [Fact]
    public async Task DeleteAsync_RemovesOnlyThatRowAsync()
    {
        var noteId = await InsertNoteAsync();
        var doomed = CreateAttachment(noteId, AttachmentKind.Image);
        var survivor = CreateAttachment(noteId, AttachmentKind.Image);

        await _attachments.InsertAsync(doomed, CancellationToken.None);
        await _attachments.InsertAsync(survivor, CancellationToken.None);

        await _attachments.DeleteAsync(doomed.Id, CancellationToken.None);

        Assert.Null(await _attachments.GetAsync(doomed.Id, CancellationToken.None));
        Assert.NotNull(await _attachments.GetAsync(survivor.Id, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteForNoteAsync_RemovesEveryRowForThatNoteOnlyAsync()
    {
        var mine = await InsertNoteAsync();
        var theirs = await InsertNoteAsync();

        await _attachments.InsertAsync(CreateAttachment(mine, AttachmentKind.Image), CancellationToken.None);
        await _attachments.InsertAsync(CreateAttachment(mine, AttachmentKind.Image), CancellationToken.None);
        await _attachments.InsertAsync(CreateAttachment(theirs, AttachmentKind.Image), CancellationToken.None);

        await _attachments.DeleteForNoteAsync(mine, CancellationToken.None);

        Assert.Equal(0, await _attachments.CountForNoteAsync(mine, CancellationToken.None));
        Assert.Equal(1, await _attachments.CountForNoteAsync(theirs, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteANote_CascadesTheAttachmentRowsAsync()
    {
        var noteId = await InsertNoteAsync();
        var attachment = CreateAttachment(noteId, AttachmentKind.Image);
        await _attachments.InsertAsync(attachment, CancellationToken.None);

        await _notes.DeleteAsync(noteId, CancellationToken.None);

        Assert.Null(await _attachments.GetAsync(attachment.Id, CancellationToken.None));
        Assert.Empty(await _attachments.ListAllFileNamesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ListForNoteAsync_MoreRowsThanTheCap_IsBoundedAsync()
    {
        // PLAN section 14 asserts that every list query is bounded by an explicit limit, and this
        // one was the exception: it argued that attachments per note are self-limiting, which a
        // held-down paste shortcut, a script or a bulk import all break. The panel that renders
        // the result does not virtualise.
        var noteId = await InsertNoteAsync();
        var rowCount = AppConstants.MAX_ATTACHMENTS_PER_NOTE + 5;

        await InsertManyAsync(noteId, rowCount);

        var listed = await _attachments.ListForNoteAsync(noteId, CancellationToken.None);

        Assert.Equal(rowCount, await _attachments.CountForNoteAsync(noteId, CancellationToken.None));
        Assert.Equal(AppConstants.MAX_ATTACHMENTS_PER_NOTE, listed.Count);
    }

    /// <summary>
    /// Inserts <paramref name="rowCount"/> attachment rows in one transaction, straight through
    /// the context.
    /// </summary>
    /// <remarks>
    /// Deliberately not <c>InsertAsync</c> in a loop: two thousand of those is two thousand
    /// connection opens and two thousand transactions, which would make one test dominate the
    /// suite's running time to prove something about a row cap.
    /// </remarks>
    private Task InsertManyAsync(Guid noteId, int rowCount)
    {
        var createdUtc = DateTime.UtcNow;
        List<AttachmentEntity> rows = [];
        for (var index = 0; index < rowCount; index++)
        {
            var attachmentId = Guid.NewGuid();
            rows.Add(new AttachmentEntity
            {
                Id = attachmentId,
                NoteId = noteId,
                Kind = (int)AttachmentKind.Image,
                DisplayName = "bulk",
                FileName = FileNameSanitizer.CreateStoredName(attachmentId, AppConstants.PNG_EXTENSION),
                ContentType = AppConstants.PNG_CONTENT_TYPE,
                ByteSize = 1,
                SortOrder = index,
                CreatedUtc = createdUtc
            });
        }

        return _environment.InsertRowsAsync(rows, CancellationToken.None);
    }

    private async Task<Guid> InsertNoteAsync()
    {
        Note note = new()
        {
            Title = "host note",
            Content = string.Empty,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };

        await _notes.InsertAsync(note, CancellationToken.None);
        return note.Id;
    }

    private static Attachment CreateAttachment(Guid noteId, AttachmentKind kind)
    {
        var extension = kind == AttachmentKind.Recording ? AppConstants.RECORDING_EXTENSION : AppConstants.PNG_EXTENSION;

        return new Attachment
        {
            NoteId = noteId,
            Kind = kind,
            DisplayName = "attachment",
            FileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), extension),
            ContentType = kind == AttachmentKind.Recording ? AppConstants.RECORDING_CONTENT_TYPE : AppConstants.PNG_CONTENT_TYPE,
            ByteSize = 256,
            CreatedUtc = DateTime.UtcNow
        };
    }
}
