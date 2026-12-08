using System.Buffers.Binary;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers adding, importing, deleting and reconciling attachments.</summary>
/// <remarks>
/// <para>
/// <b><c>ImportFileAsync_ExtensionLiesAboutTheContent_IsRejected</c> is the security test.</b>
/// Attachments live in a folder the shell-open command is willing to launch things from, so a
/// file whose bytes disagree with its name must never get in. The check happens before a single
/// byte is copied, which is also why the companion test asserts that nothing was written.
/// </para>
/// <para>
/// <c>SweepOrphansAsync</c> is the crash-recovery half: it removes exactly the files the
/// database has no row for, which is what a process death between the row delete and the file
/// delete leaves behind.
/// </para>
/// </remarks>
public sealed class AttachmentServiceTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly AttachmentRepository _attachments;
    private readonly AttachmentFileStore _fileStore;
    private readonly AttachmentService _service;

    private Guid _noteId;

    public AttachmentServiceTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _attachments = new AttachmentRepository(_environment.ConnectionFactory);
        _fileStore = new AttachmentFileStore(_environment.Paths, _environment.Log);
        _service = new AttachmentService(_attachments, _notes, _fileStore, _environment.Paths, _environment.Log);
    }

    public async Task InitializeAsync()
    {
        await _environment.MigrateAsync(CancellationToken.None);

        Note note = new()
        {
            Title = "host note",
            Content = string.Empty,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };

        await _notes.InsertAsync(note, CancellationToken.None);
        _noteId = note.Id;
    }

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AddImageAsync_StoresTheBytesAndTheRowAsync()
    {
        var png = MakePng(120, 80);

        var attachment = await _service.AddImageAsync(_noteId, "screenshot", png, CancellationToken.None);

        Assert.Equal(AttachmentKind.Image, attachment.Kind);
        Assert.Equal("screenshot", attachment.DisplayName);
        Assert.Equal(AppConstants.PNG_CONTENT_TYPE, attachment.ContentType);
        Assert.Equal(120, attachment.Width);
        Assert.Equal(80, attachment.Height);
        Assert.Equal(png.Length, attachment.ByteSize);
        Assert.True(_fileStore.Exists(attachment.FileName));
        Assert.NotNull(await _attachments.GetAsync(attachment.Id, CancellationToken.None));
    }

    [Fact]
    public async Task AddImageAsync_BlankDisplayName_GetsAGeneratedOneAsync()
    {
        var attachment = await _service.AddImageAsync(_noteId, "  ", MakePng(10, 10), CancellationToken.None);

        Assert.StartsWith("Image ", attachment.DisplayName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AddImageAsync_StoredNameIsMachineGeneratedNotTheDisplayNameAsync()
    {
        var attachment = await _service.AddImageAsync(
            _noteId, "../../etc/passwd", MakePng(10, 10), CancellationToken.None);

        Assert.True(FileNameSanitizer.IsSafeStoredName(attachment.FileName));
        Assert.Equal("../../etc/passwd", attachment.DisplayName);
    }

    [Fact]
    public async Task AddImageAsync_BytesThatAreNotAnImage_AreRejectedAndNothingIsWrittenAsync()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AddImageAsync(_noteId, "fake", "MZ this is an executable"u8.ToArray(), CancellationToken.None));

        Assert.Empty(_fileStore.ListFileNames());
        Assert.Equal(0, await _attachments.CountForNoteAsync(_noteId, CancellationToken.None));
    }

    [Fact]
    public async Task AddImageAsync_SuccessiveAdds_GetIncreasingSortOrdersAsync()
    {
        var first = await _service.AddImageAsync(_noteId, "one", MakePng(10, 10), CancellationToken.None);
        var second = await _service.AddImageAsync(_noteId, "two", MakePng(10, 10), CancellationToken.None);

        Assert.Equal(0, first.SortOrder);
        Assert.Equal(1, second.SortOrder);
    }

    [Fact]
    public async Task ReplaceImageAsync_KeepsTheOriginalAndPointsTheRowAtTheNewBytesAsync()
    {
        var original = MakePng(120, 80);
        var attachment = await _service.AddImageAsync(_noteId, "shot", original, CancellationToken.None);
        Assert.False(_service.HasOriginalImage(attachment));

        var edited = MakePng(120, 80);
        var replaced = await _service.ReplaceImageAsync(attachment.Id, edited, CancellationToken.None);

        Assert.Equal(attachment.Id, replaced.Id);
        Assert.Equal(edited.Length, replaced.ByteSize);
        Assert.True(_service.HasOriginalImage(replaced));
        Assert.True(_fileStore.Exists(replaced.FileName));

        var originalName = _fileStore.FindOriginalFileName(attachment.Id);
        Assert.NotNull(originalName);
        using var stream = _fileStore.OpenReadOriginal(originalName);
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer);
        Assert.Equal(original, buffer.ToArray());
    }

    [Fact]
    public async Task ReplaceImageAsync_Twice_KeepsTheFirstOriginalAsync()
    {
        var first = MakePng(40, 40);
        var attachment = await _service.AddImageAsync(_noteId, "shot", first, CancellationToken.None);

        await _service.ReplaceImageAsync(attachment.Id, MakePng(40, 40), CancellationToken.None);
        await _service.ReplaceImageAsync(attachment.Id, MakePng(40, 40), CancellationToken.None);

        var restored = await _service.RestoreOriginalImageAsync(attachment.Id, CancellationToken.None);

        Assert.Equal(first.Length, restored.ByteSize);
        Assert.False(_service.HasOriginalImage(restored));
        using var stream = _fileStore.OpenRead(restored.FileName);
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer);
        Assert.Equal(first, buffer.ToArray());
    }

    [Fact]
    public async Task ReplaceImageAsync_TwiceOnAWebp_RestoresTheWebpNotTheFirstEditAsync()
    {
        // Markup saves PNG, so the stored name changes from .webp to .png after the first edit;
        // .webp sorts after .png, so a second preserved copy would be the one found first.
        byte[] webp = [.. "RIFF"u8, 8, 0, 0, 0, .. "WEBP"u8];
        var attachment = await _service.AddImageAsync(_noteId, "shot", webp, CancellationToken.None);

        await _service.ReplaceImageAsync(attachment.Id, MakePng(40, 40), CancellationToken.None);
        await _service.ReplaceImageAsync(attachment.Id, MakePng(50, 50), CancellationToken.None);

        var restored = await _service.RestoreOriginalImageAsync(attachment.Id, CancellationToken.None);

        Assert.EndsWith(".webp", restored.FileName, StringComparison.Ordinal);
        using var stream = _fileStore.OpenRead(restored.FileName);
        using MemoryStream buffer = new();
        await stream.CopyToAsync(buffer);
        Assert.Equal(webp, buffer.ToArray());
    }

    [Fact]
    public async Task RestoreOriginalImageAsync_WithoutAnEdit_IsRefusedAsync()
    {
        var attachment = await _service.AddImageAsync(_noteId, "shot", MakePng(10, 10), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.RestoreOriginalImageAsync(attachment.Id, CancellationToken.None));
    }

    [Fact]
    public async Task ReplaceImageAsync_RejectsBytesThatAreNotAPictureAsync()
    {
        var attachment = await _service.AddImageAsync(_noteId, "shot", MakePng(10, 10), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ReplaceImageAsync(attachment.Id, "not a picture"u8.ToArray(), CancellationToken.None));

        Assert.False(_service.HasOriginalImage(attachment));
    }

    [Fact]
    public async Task DeleteAsync_RemovesThePreservedOriginalTooAsync()
    {
        var attachment = await _service.AddImageAsync(_noteId, "shot", MakePng(10, 10), CancellationToken.None);
        await _service.ReplaceImageAsync(attachment.Id, MakePng(10, 10), CancellationToken.None);
        Assert.NotNull(_fileStore.FindOriginalFileName(attachment.Id));

        await _service.DeleteAsync(attachment.Id, CancellationToken.None);

        Assert.Null(_fileStore.FindOriginalFileName(attachment.Id));
    }

    [Fact]
    public async Task DeleteAsync_ForgetsTheEditKeptForIt_WithItsVoiceTakesAsync()
    {
        var attachment = await _service.AddImageAsync(_noteId, "shot", MakePng(10, 10), CancellationToken.None);
        EditProjectStore store = new(_environment.Paths.RootDirectory, NullLogSink.Instance);
        await store.SaveAsync(attachment.Id, EditDecisionList.Whole(3_000).Cut(0, 1_000), CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(store.FolderFor(attachment.Id), "voice-take.wav"), "take");
        Assert.True(store.Has(attachment.Id));

        await _service.DeleteAsync(attachment.Id, CancellationToken.None);

        Assert.False(Directory.Exists(store.FolderFor(attachment.Id)));
    }

    [Fact]
    public async Task DeleteAsync_RecordingOpenInThePlayer_RemovesItsFileAsync()
    {
        var sourcePath = Path.Combine(_environment.RootDirectory, "playing.nxrec");
        WriteRecording(sourcePath, width: 64, height: 48, frameCount: 2, durationMs: 200);
        var attachment = await _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None);

        // The viewer still holds its reader while the delete runs, and is only told afterwards.
        using var reader = RecordingReader.OpenFile(_fileStore.GetFullPath(attachment.FileName));

        await _service.DeleteAsync(attachment.Id, CancellationToken.None);

        Assert.False(_fileStore.Exists(attachment.FileName));
        Assert.Equal(2, reader.FrameCount);
    }

    [Fact]
    public async Task ImportFileAsync_RealPng_IsAcceptedAndCopiedAsync()
    {
        var sourcePath = _environment.CreateScratchFile("diagram.png", MakePng(64, 48));

        var attachment = await _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None);

        Assert.Equal("diagram.png", attachment.DisplayName);
        Assert.Equal(64, attachment.Width);
        Assert.Equal(48, attachment.Height);
        Assert.True(_fileStore.Exists(attachment.FileName));
        Assert.True(File.Exists(sourcePath), "importing copies rather than moving the user's file");
    }

    [Fact]
    public async Task ImportFileAsync_Mp4_IsKeptAsAVideoTheEditorCanOpenAsync()
    {
        var sourcePath = _environment.CreateScratchFile("Recording.MP4", "\0\0\0\u0018ftypisom not really a movie"u8);

        var attachment = await _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None);

        Assert.Equal(AttachmentKind.File, attachment.Kind);
        Assert.Equal(AppConstants.MP4_CONTENT_TYPE, attachment.ContentType);
        Assert.True(RecordingEditService.IsEditableKind(attachment));
    }

    [Fact]
    public async Task ImportFileAsync_OtherVideo_GetsItsOwnTypeButIsNotEditableAsync()
    {
        var sourcePath = _environment.CreateScratchFile("clip.webm", "webm bytes"u8);

        var attachment = await _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None);

        Assert.Equal("video/webm", attachment.ContentType);
        Assert.False(RecordingEditService.IsEditableKind(attachment));
    }

    [Fact]
    public async Task ImportFileAsync_PlainFile_KeepsTheGenericTypeAsync()
    {
        var sourcePath = _environment.CreateScratchFile("notes.txt", "hello"u8);

        var attachment = await _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None);

        Assert.Equal(AppConstants.GENERIC_FILE_CONTENT_TYPE, attachment.ContentType);
        Assert.False(RecordingEditService.IsEditableKind(attachment));
    }

    [Fact]
    public async Task LinkFileAsync_Mp4_IsLinkedAsAVideoAsync()
    {
        var sourcePath = _environment.CreateScratchFile("linked.mp4", "\0\0\0\u0018ftypisom"u8);

        var attachment = await _service.LinkFileAsync(_noteId, sourcePath, CancellationToken.None);

        Assert.Equal(AppConstants.MP4_CONTENT_TYPE, attachment.ContentType);
    }

    [Fact]
    public void IsEditableKind_OlderMp4KeptAsAPlainFile_IsStillEditable()
    {
        Attachment older = new()
        {
            Kind = AttachmentKind.File,
            FileName = "0f3c.mp4",
            DisplayName = "Recording.mp4",
            ContentType = AppConstants.GENERIC_FILE_CONTENT_TYPE
        };

        Assert.True(RecordingEditService.IsEditableKind(older));
    }

    [Fact]
    public async Task ImportFileAsync_ExtensionLiesAboutTheContent_IsRejectedAsync()
    {
        // A PNG named as a JPEG. The bytes are a perfectly valid image, so only the content check
        // catches it — which is the same check that stops a renamed executable.
        var sourcePath = _environment.CreateScratchFile("actually-a-png.jpg", MakePng(32, 32));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None));

        Assert.Contains("contents are", exception.Message, StringComparison.Ordinal);
        Assert.Empty(_fileStore.ListFileNames());
        Assert.Equal(0, await _attachments.CountForNoteAsync(_noteId, CancellationToken.None));
    }

    [Fact]
    public async Task ImportFileAsync_ExecutableRenamedAsAnImage_IsRejectedAsync()
    {
        var sourcePath = _environment.CreateScratchFile("payload.png", "MZ\u0090\u0000\u0003 not an image at all"u8);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None));

        Assert.Empty(_fileStore.ListFileNames());
    }

    [Fact]
    public async Task ImportFileAsync_EmptyFile_IsRejectedAsync()
    {
        var sourcePath = _environment.CreateScratchFile("nothing.png", []);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None));
    }

    [Fact]
    public async Task ImportFileAsync_MissingFile_ThrowsAsync()
    {
        var missing = Path.Combine(_environment.RootDirectory, "nope.png");

        await Assert.ThrowsAsync<FileNotFoundException>(
            () => _service.ImportFileAsync(_noteId, missing, CancellationToken.None));
    }

    [Fact]
    public async Task ImportFileAsync_ValidRecording_IsAcceptedWithItsMetadataAsync()
    {
        var sourcePath = Path.Combine(_environment.RootDirectory, "clip.nxrec");
        WriteRecording(sourcePath, width: 800, height: 600, frameCount: 4, durationMs: 500);

        var attachment = await _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None);

        Assert.Equal(AttachmentKind.Recording, attachment.Kind);
        Assert.Equal(AppConstants.RECORDING_CONTENT_TYPE, attachment.ContentType);
        Assert.Equal(800, attachment.Width);
        Assert.Equal(600, attachment.Height);
        Assert.Equal(500, attachment.DurationMs);
        Assert.EndsWith(AppConstants.RECORDING_EXTENSION, attachment.FileName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ImportFileAsync_UnreadableRecording_IsRejectedBeforeAnythingIsCopiedAsync()
    {
        var sourcePath = _environment.CreateScratchFile("broken.nxrec", "this is not a recording at all, not even close"u8);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.ImportFileAsync(_noteId, sourcePath, CancellationToken.None));

        Assert.Empty(_fileStore.ListFileNames());
    }

    [Fact]
    public async Task AddRecordingAsync_ZeroFrames_IsRefusedAsync()
    {
        RecordingResult result = new(
            "00000000000000000000000000000001.nxrec", 32, 100, 100, 0, 0, StoppedByCap: false, RecordingOutcome.DiscardedEmpty);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AddRecordingAsync(_noteId, "clip", result, CancellationToken.None));
    }

    [Fact]
    public async Task AddRecordingAsync_MissingFile_IsRefusedAsync()
    {
        RecordingResult result = new(
            "00000000000000000000000000000002.nxrec", 32, 100, 100, 5, 600, StoppedByCap: false, RecordingOutcome.Committed);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AddRecordingAsync(_noteId, "clip", result, CancellationToken.None));
    }

    [Fact]
    public async Task AddRecordingAsync_CommittedFile_CreatesTheRowWithTheSessionsMetadataAsync()
    {
        var attachmentId = Guid.NewGuid();
        var fileName = FileNameSanitizer.CreateStoredName(attachmentId, AppConstants.RECORDING_EXTENSION);
        var byteSize = await _fileStore.WriteAsync(fileName, "pretend recording"u8.ToArray(), CancellationToken.None);

        RecordingResult result = new(fileName, byteSize, 1920, 1080, 42, 5250, StoppedByCap: true, RecordingOutcome.Committed);

        var attachment = await _service.AddRecordingAsync(_noteId, "the repro", result, CancellationToken.None);

        Assert.Equal(attachmentId, attachment.Id);
        Assert.Equal("the repro", attachment.DisplayName);
        Assert.Equal(1920, attachment.Width);
        Assert.Equal(5250, attachment.DurationMs);
        Assert.Equal(byteSize, attachment.ByteSize);
    }

    [Fact]
    public async Task CopyToNoteAsync_StoredMp4_KeepsItsTypeSizeAndLengthAsync()
    {
        var attachmentId = Guid.NewGuid();
        var fileName = FileNameSanitizer.CreateStoredName(attachmentId, AppConstants.MP4_EXTENSION);
        var byteSize = await _fileStore.WriteAsync(fileName, "pretend mp4"u8.ToArray(), CancellationToken.None);
        RecordingResult result = new(fileName, byteSize, 1280, 720, 30, 83000, StoppedByCap: false, RecordingOutcome.Committed);
        var source = await _service.AddRecordingAsync(_noteId, "Recording1", result, CancellationToken.None);
        var otherId = await InsertNoteAsync("other");

        var copy = await _service.CopyToNoteAsync(source.Id, otherId, CancellationToken.None);

        Assert.NotEqual(source.Id, copy.Id);
        Assert.Equal(otherId, copy.NoteId);
        Assert.Equal(AttachmentKind.File, copy.Kind);
        Assert.Equal(AppConstants.MP4_CONTENT_TYPE, copy.ContentType);
        Assert.Equal(83000, copy.DurationMs);
        Assert.Equal(1280, copy.Width);
        Assert.Equal(720, copy.Height);
        Assert.Equal(byteSize, copy.ByteSize);
        Assert.Equal("Recording1", copy.DisplayName);
        Assert.NotEqual(source.FileName, copy.FileName);
        Assert.True(_fileStore.Exists(copy.FileName));
        Assert.True(_fileStore.Exists(source.FileName));
    }

    [Fact]
    public async Task CopyToNoteAsync_NameTakenThere_GetsTheNextFreeSuffixAsync()
    {
        var otherId = await InsertNoteAsync("other");
        await _service.AddImageAsync(otherId, "Screenshot1", MakePng(10, 10), CancellationToken.None);
        await _service.AddImageAsync(otherId, "Screenshot1 (2)", MakePng(10, 10), CancellationToken.None);
        var source = await _service.AddImageAsync(_noteId, "Screenshot1", MakePng(20, 20), CancellationToken.None);

        var copy = await _service.CopyToNoteAsync(source.Id, otherId, CancellationToken.None);

        Assert.Equal("Screenshot1 (3)", copy.DisplayName);
        Assert.Equal(20, copy.Width);
    }

    [Fact]
    public async Task CopyToNoteAsync_SameNote_ReturnsTheAttachmentItselfAsync()
    {
        var source = await _service.AddImageAsync(_noteId, "here", MakePng(10, 10), CancellationToken.None);

        var copy = await _service.CopyToNoteAsync(source.Id, _noteId, CancellationToken.None);

        Assert.Equal(source.Id, copy.Id);
        Assert.Single(await _service.ListAsync(_noteId, CancellationToken.None));
    }

    [Fact]
    public async Task RenameAsync_ChangesTheLabelOnlyAsync()
    {
        var attachment = await _service.AddImageAsync(_noteId, "before", MakePng(10, 10), CancellationToken.None);

        // The stored name comes back, so the tile and the note's links use exactly it.
        Assert.Equal("after", await _service.RenameAsync(attachment.Id, "  after  ", CancellationToken.None));

        var loaded = await _attachments.GetAsync(attachment.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal("after", loaded.DisplayName);
        Assert.Equal(attachment.FileName, loaded.FileName);
    }

    [Fact]
    public async Task RenameAsync_BlankName_IsRefusedAsync()
    {
        var attachment = await _service.AddImageAsync(_noteId, "before", MakePng(10, 10), CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(
            () => _service.RenameAsync(attachment.Id, "   ", CancellationToken.None));
    }

    [Fact]
    public async Task DeleteAsync_RemovesTheRowTheFileAndTheThumbnailAsync()
    {
        var attachment = await _service.AddImageAsync(_noteId, "doomed", MakePng(10, 10), CancellationToken.None);

        var thumbnailPath = _environment.Paths.GetThumbnailPath(attachment.Id);
        await File.WriteAllTextAsync(thumbnailPath, "pretend thumbnail", CancellationToken.None);

        await _service.DeleteAsync(attachment.Id, CancellationToken.None);

        Assert.Null(await _attachments.GetAsync(attachment.Id, CancellationToken.None));
        Assert.False(_fileStore.Exists(attachment.FileName));
        Assert.False(File.Exists(thumbnailPath));
    }

    [Fact]
    public async Task DeleteAsync_UnknownId_IsANoOpAsync()
    {
        await _service.DeleteAsync(Guid.NewGuid(), CancellationToken.None);
    }

    [Fact]
    public async Task ListAsync_ReturnsOnlyThatNotesAttachmentsAsync()
    {
        await _service.AddImageAsync(_noteId, "mine", MakePng(10, 10), CancellationToken.None);

        Assert.Single(await _service.ListAsync(_noteId, CancellationToken.None));
        Assert.Empty(await _service.ListAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task SweepOrphansAsync_QuarantinesTheFilesWithNoRowRatherThanDeletingThemAsync()
    {
        var kept = await _service.AddImageAsync(_noteId, "kept", MakePng(10, 10), CancellationToken.None);

        // Two files with no row, exactly as a crash between the row delete and the file delete
        // would leave behind, and old enough that no live process could still be committing them.
        var orphanOne = await WriteAgedOrphanAsync(AppConstants.PNG_EXTENSION);
        var orphanTwo = await WriteAgedOrphanAsync(AppConstants.RECORDING_EXTENSION);

        var removed = await _service.SweepOrphansAsync(CancellationToken.None);

        Assert.Equal(2, removed);
        Assert.True(_fileStore.Exists(kept.FileName));
        Assert.False(_fileStore.Exists(orphanOne));
        Assert.False(_fileStore.Exists(orphanTwo));

        Assert.True(
            File.Exists(Path.Combine(_environment.Paths.OrphansDirectory, orphanOne)),
            "a swept orphan is moved to quarantine, because the database that made it look orphaned may itself be the mistake");
        Assert.True(File.Exists(Path.Combine(_environment.Paths.OrphansDirectory, orphanTwo)));
    }

    [Fact]
    public async Task SweepOrphansAsync_MonthOldOrphan_SurvivesItsFirstSweepInQuarantineAsync()
    {
        await _service.AddImageAsync(_noteId, "kept", MakePng(10, 10), CancellationToken.None);
        var orphan = await WriteAgedOrphanAsync(AppConstants.PNG_EXTENSION);
        File.SetLastWriteTimeUtc(_fileStore.GetFullPath(orphan), DateTime.UtcNow.AddDays(-30));

        await _service.SweepOrphansAsync(CancellationToken.None);

        Assert.True(File.Exists(Path.Combine(_environment.Paths.OrphansDirectory, orphan)));
    }

    [Fact]
    public async Task SweepOrphansAsync_FileYoungerThanTheGracePeriod_IsLeftAloneAsync()
    {
        await _service.AddImageAsync(_noteId, "kept", MakePng(10, 10), CancellationToken.None);

        // Written just now and with no row yet: exactly the state a second instance is in between
        // committing its bytes and inserting the row.
        var justCommitted = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.PNG_EXTENSION);
        await _fileStore.WriteAsync(justCommitted, "in flight"u8.ToArray(), CancellationToken.None);

        Assert.Equal(0, await _service.SweepOrphansAsync(CancellationToken.None));
        Assert.True(_fileStore.Exists(justCommitted));
    }

    [Fact]
    public async Task SweepOrphansAsync_DatabaseListsNoAttachments_SweepsNothingAsync()
    {
        // The C1 scenario: the database was lost, restored from an older backup, or created fresh
        // by this run, so every file in attachments/ looks orphaned at once.
        var first = await WriteAgedOrphanAsync(AppConstants.PNG_EXTENSION);
        var second = await WriteAgedOrphanAsync(AppConstants.RECORDING_EXTENSION);

        Assert.Equal(0, await _service.SweepOrphansAsync(CancellationToken.None));
        Assert.True(_fileStore.Exists(first), "an empty keep-set is a missing database, not a folder full of garbage");
        Assert.True(_fileStore.Exists(second));
    }

    [Fact]
    public async Task SweepOrphansAsync_FileThisApplicationCouldNotHaveWritten_IsLeftAloneAsync()
    {
        await _service.AddImageAsync(_noteId, "kept", MakePng(10, 10), CancellationToken.None);

        // NOTPAD_DATA_DIR is accepted verbatim, so the attachments folder can turn out to be
        // somebody's real directory. Only machine-generated names are candidates.
        var strangerPath = Path.Combine(_environment.Paths.AttachmentsDirectory, "holiday-photo.png");
        await File.WriteAllTextAsync(strangerPath, "not ours", CancellationToken.None);
        File.SetLastWriteTimeUtc(strangerPath, DateTime.UtcNow.AddHours(-2));

        Assert.Equal(0, await _service.SweepOrphansAsync(CancellationToken.None));
        Assert.True(File.Exists(strangerPath));
    }

    [Fact]
    public async Task SweepOrphansAsync_RootWithNeitherMarkerNorDatabase_RefusesToSweepAsync()
    {
        await _service.AddImageAsync(_noteId, "kept", MakePng(10, 10), CancellationToken.None);
        var orphan = await WriteAgedOrphanAsync(AppConstants.PNG_EXTENSION);

        // The pool holds the database file open, so it has to be released before it can be moved
        // out of the way to simulate a root this application did not create.
        NotPadDbContextFactory.ClearPools();
        File.Delete(_environment.Paths.DataMarkerPath);
        var movedDatabase = _environment.Paths.DatabasePath + ".aside";
        File.Move(_environment.Paths.DatabasePath, movedDatabase);

        try
        {
            Assert.Equal(0, _fileStore.SweepOrphans(new HashSet<string>(StringComparer.Ordinal) { "something.png" }));
            Assert.True(_fileStore.Exists(orphan));
        }
        finally
        {
            File.Move(movedDatabase, _environment.Paths.DatabasePath);
        }
    }

    [Fact]
    public async Task SweepOrphansAsync_RemovesThumbnailsWhoseAttachmentIsGoneAsync()
    {
        var kept = await _service.AddImageAsync(_noteId, "kept", MakePng(10, 10), CancellationToken.None);

        var keptThumbnail = _environment.Paths.GetThumbnailPath(kept.Id);
        var strayThumbnail = _environment.Paths.GetThumbnailPath(Guid.NewGuid());

        await File.WriteAllTextAsync(keptThumbnail, "kept", CancellationToken.None);
        await File.WriteAllTextAsync(strayThumbnail, "stray", CancellationToken.None);
        File.SetLastWriteTimeUtc(keptThumbnail, DateTime.UtcNow.AddHours(-2));
        File.SetLastWriteTimeUtc(strayThumbnail, DateTime.UtcNow.AddHours(-2));

        await _service.SweepOrphansAsync(CancellationToken.None);

        Assert.True(File.Exists(keptThumbnail));
        Assert.False(File.Exists(strayThumbnail));
    }

    [Fact]
    public async Task SweepOrphansAsync_NothingToDo_ReturnsZeroAsync()
    {
        await _service.AddImageAsync(_noteId, "kept", MakePng(10, 10), CancellationToken.None);

        Assert.Equal(0, await _service.SweepOrphansAsync(CancellationToken.None));
    }

    [Fact]
    public async Task PurgeExpiredQuarantine_RemovesOnlyWhatHasOutlivedTheRetentionWindowAsync()
    {
        Directory.CreateDirectory(_environment.Paths.OrphansDirectory);

        var fresh = Path.Combine(_environment.Paths.OrphansDirectory, "fresh.png");
        var stale = Path.Combine(_environment.Paths.OrphansDirectory, "stale.png");

        await File.WriteAllTextAsync(fresh, "recent", CancellationToken.None);
        await File.WriteAllTextAsync(stale, "old", CancellationToken.None);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddDays(-8));

        Assert.Equal(1, _fileStore.PurgeExpiredQuarantine());
        Assert.True(File.Exists(fresh), "the recovery window is the whole point of quarantining rather than deleting");
        Assert.False(File.Exists(stale));
    }

    [Fact]
    public async Task AddImageAsync_ImageLargerThanThePixelCeiling_IsRefusedBeforeAnythingIsWrittenAsync()
    {
        // A 24-byte PNG header is enough to claim any size at all. The bytes never reach a decoder.
        var bomb = MakePng(30000, 30000);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AddImageAsync(_noteId, "bomb", bomb, CancellationToken.None));

        Assert.Contains("will decode", exception.Message, StringComparison.Ordinal);
        Assert.Empty(_fileStore.ListFileNames());
    }

    [Fact]
    public async Task AddImageAsync_BytesLargerThanTheImportCap_AreRefusedAsync()
    {
        // The clipboard is a cross-process input: any process running as this user can put an
        // arbitrarily large bitmap on it, and Ctrl+Shift+V is all it takes to store it.
        var oversized = new byte[AppConstants.MAX_IMPORT_BYTES + 1];

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AddImageAsync(_noteId, "huge", oversized, CancellationToken.None));

        Assert.Contains("the limit is", exception.Message, StringComparison.Ordinal);
        Assert.Empty(_fileStore.ListFileNames());
    }

    [Fact]
    public async Task AddRecordingAsync_NoteDeletedWhileRecording_KeepsTheBytesAndSaysWhereTheyAreAsync()
    {
        var fileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.RECORDING_EXTENSION);
        var byteSize = await _fileStore.WriteAsync(fileName, "irreplaceable"u8.ToArray(), CancellationToken.None);

        RecordingResult result = new(fileName, byteSize, 640, 480, 12, 4000, StoppedByCap: false, RecordingOutcome.Committed);

        await _notes.DeleteAsync(_noteId, CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AddRecordingAsync(_noteId, "clip", result, CancellationToken.None));

        Assert.Contains(fileName, exception.Message, StringComparison.Ordinal);
        Assert.True(
            _fileStore.Exists(fileName),
            "a recording is the only copy of something that already happened; a failed row must never destroy it");
    }

    [Fact]
    public async Task AddRecordingAsync_AbortedResult_IsRefusedAsync()
    {
        RecordingResult result = new(
            "00000000000000000000000000000003.nxrec", 0, 100, 100, 7, 900, StoppedByCap: false, RecordingOutcome.Aborted);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.AddRecordingAsync(_noteId, "clip", result, CancellationToken.None));
    }

    /// <summary>A second note to copy attachments into.</summary>
    private async Task<Guid> InsertNoteAsync(string title)
    {
        Note note = new()
        {
            Title = title,
            Content = string.Empty,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };

        await _notes.InsertAsync(note, CancellationToken.None);
        return note.Id;
    }

    /// <summary>Writes an attachment-shaped file with no row, aged past the sweep's grace period.</summary>
    private async Task<string> WriteAgedOrphanAsync(string extension)
    {
        var fileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), extension);
        await _fileStore.WriteAsync(fileName, "orphan"u8.ToArray(), CancellationToken.None);
        File.SetLastWriteTimeUtc(_fileStore.GetFullPath(fileName), DateTime.UtcNow.AddHours(-2));

        return fileName;
    }

    /// <summary>
    /// A well-formed PNG signature, IHDR and IEND declaring
    /// <paramref name="width"/> x <paramref name="height"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>A header rather than a picture, deliberately.</b> Nothing on the paths under test
    /// decodes an image: <see cref="ImageProbe"/> reads the signature and the IHDR fields, the
    /// file store copies bytes, and the repository writes a row. Encoding a real image with the
    /// real codec made every test in this class depend on a native imaging library, and on a
    /// Debian container without <c>libfontconfig1</c> that failed sixteen tests about attachment
    /// bookkeeping with a message about <c>libSkiaSharp</c>. The codec has its own tests, where
    /// that dependency is the point rather than an accident.
    /// </para>
    /// <para>
    /// The chunk CRCs are real, so this is a valid PNG prefix rather than a lookalike, and a
    /// future test that does decode one would get an honest failure rather than a puzzling one.
    /// </para>
    /// </remarks>
    private static byte[] MakePng(int width, int height)
    {
        byte[] ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8;    // bit depth
        ihdr[9] = 6;    // colour type: truecolour with alpha

        using MemoryStream stream = new();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(stream, "IHDR"u8, ihdr);
        WriteChunk(stream, "IEND"u8, []);

        return stream.ToArray();
    }

    /// <summary>Writes one PNG chunk: length, type, data, and the CRC over type and data.</summary>
    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);

        var covered = new byte[type.Length + data.Length];
        type.CopyTo(covered);
        data.CopyTo(covered.AsSpan(type.Length));
        stream.Write(covered);

        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32.Compute(covered));
        stream.Write(crc);
    }

    private static void WriteRecording(string path, int width, int height, int frameCount, int durationMs)
    {
        using var stream = File.Create(path);
        using var writer = RecordingWriter.Create(stream, width, height, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true);

        for (var index = 0; index < frameCount; index++)
        {
            writer.WriteFrame(index * 125, [(byte)index, 1, 2, 3]);
        }

        writer.Complete(durationMs);
    }
}
