using System.Security.Cryptography;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using Xunit;

namespace NotPad.Tests;

/// <summary>Saving an edit: a new attachment beside an untouched original, and nothing left behind when it fails.</summary>
/// <remarks>
/// The bug classes are a lost or altered original, a row without a file (or a file without a row) after a cancel, and
/// a second edit colliding with the first's name. Real repositories and the real file store are used because the
/// promise is about what ends up on disk and in the database.
/// </remarks>
public sealed class RecordingEditServiceTests : IAsyncLifetime
{
    private const int WIDTH = 64;
    private const int HEIGHT = 48;
    private const int FRAME_COUNT = 30;
    private const int FRAME_SPACING_MS = 100;
    private const int DURATION_MS = FRAME_COUNT * FRAME_SPACING_MS;

    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly AttachmentFileStore _fileStore;
    private readonly AttachmentService _attachments;

    private Guid _noteId;

    public RecordingEditServiceTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _fileStore = new AttachmentFileStore(_environment.Paths, _environment.Log);
        _attachments = new AttachmentService(
            new AttachmentRepository(_environment.ConnectionFactory), _notes, _fileStore, _environment.Paths, _environment.Log);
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
    public async Task SaveNxrec_AddsANewAttachment_OriginalUntouchedAsync()
    {
        var original = await AddNxrecAsync();
        var originalPath = _fileStore.GetFullPath(original.FileName);
        var hashBefore = SHA256.HashData(File.ReadAllBytes(originalPath));

        var saved = await NewService(() => null).SaveAsync(
            original, EditDecisionList.Whole(DURATION_MS).Cut(500, 1_500), VideoSaveOptions.Default, _noteId, "clip (edited)", null, CancellationToken.None);

        Assert.NotEqual(original.Id, saved.Id);
        Assert.Equal(AttachmentKind.Recording, saved.Kind);
        Assert.Equal("clip (edited)", saved.DisplayName);
        Assert.Equal(hashBefore, SHA256.HashData(File.ReadAllBytes(originalPath)));
        Assert.Equal(2, (await _attachments.ListAsync(_noteId)).Count);
    }

    [Fact]
    public async Task SaveNxrec_ResultDurationAndFramesAsync()
    {
        var original = await AddNxrecAsync();

        var saved = await NewService(() => null).SaveAsync(
            original, EditDecisionList.Whole(DURATION_MS).Trim(1_000, 2_000), VideoSaveOptions.Default, _noteId, "clip (edited)", null, CancellationToken.None);

        using var reader = RecordingReader.OpenFile(_fileStore.GetFullPath(saved.FileName));
        Assert.Equal(1_000, reader.DurationMs);
        Assert.Equal(10, reader.FrameCount);
        Assert.Equal(1_000, saved.DurationMs);
        Assert.Equal(WIDTH, saved.Width);
    }

    [Fact]
    public async Task SaveNxrec_Cancelled_LeavesNoFileAndNoRowAsync()
    {
        var original = await AddNxrecAsync();
        var filesBefore = _fileStore.ListFileNames().Count;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewService(() => null).SaveAsync(
            original, EditDecisionList.Whole(DURATION_MS).Cut(0, 1_000), VideoSaveOptions.Default, _noteId, "x", null, new CancellationToken(canceled: true)));

        Assert.Equal(filesBefore, _fileStore.ListFileNames().Count);
        Assert.Single(await _attachments.ListAsync(_noteId));
        Assert.Empty(StagingFiles());
    }

    [Fact]
    public async Task Save_TooShort_ThrowsAsync()
    {
        var original = await AddNxrecAsync();
        var edits = EditDecisionList.Whole(DURATION_MS).Trim(0, 100);

        var error = await Assert.ThrowsAsync<RecordingEditException>(
            () => NewService(() => null).SaveAsync(
                original, edits, VideoSaveOptions.Default, _noteId, "x", null, CancellationToken.None));

        Assert.Equal(EditDecisionList.TOO_SHORT_MESSAGE, error.Message);
    }

    [Fact]
    public async Task Save_SourceMissing_ThrowsAsync()
    {
        var original = await AddNxrecAsync();
        _fileStore.Delete(original.FileName);

        var error = await Assert.ThrowsAsync<RecordingEditException>(() => NewService(() => null).SaveAsync(
            original, EditDecisionList.Whole(DURATION_MS).Cut(0, 1_000), VideoSaveOptions.Default, _noteId, "x", null, CancellationToken.None));

        Assert.Equal(RecordingEditService.SOURCE_MISSING_MESSAGE, error.Message);
    }

    [Fact]
    public async Task SaveMp4_NoFfmpeg_ThrowsUserMessageAsync()
    {
        var mp4 = await AddFakeMp4Async();

        var error = await Assert.ThrowsAsync<RecordingEditException>(() => NewService(() => null).SaveAsync(
            mp4, EditDecisionList.Whole(DURATION_MS).Cut(0, 1_000), VideoSaveOptions.Default, _noteId, "x", null, CancellationToken.None));

        Assert.Equal(RecordingEditService.NO_FFMPEG_MESSAGE, error.Message);
    }

    [Fact]
    public async Task SaveMp4_AddsVideoMp4FileAttachment_DurationMatchesAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var mp4 = await AddRealMp4Async();

        var saved = await NewService(() => TestFfmpeg.Path).SaveAsync(
            mp4, EditDecisionList.Whole(DURATION_MS).Cut(1_000, 2_000), VideoSaveOptions.Default, _noteId, "clip (edited).mp4", null, CancellationToken.None);

        Assert.Equal(AttachmentKind.File, saved.Kind);
        Assert.Equal(AppConstants.MP4_CONTENT_TYPE, saved.ContentType);
        Assert.InRange(saved.DurationMs ?? 0, 1_850, 2_150);
        Assert.Equal(320, saved.Width);
        Assert.True(_fileStore.Exists(saved.FileName));
        Assert.Empty(StagingFiles());
    }

    [Fact]
    public async Task SaveMp4_Cancelled_CleansStagingAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var mp4 = await AddRealMp4Async();
        var filesBefore = _fileStore.ListFileNames().Count;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewService(() => TestFfmpeg.Path).SaveAsync(
            mp4, EditDecisionList.Whole(DURATION_MS).Cut(0, 1_000), VideoSaveOptions.Default, _noteId, "x", null, new CancellationToken(canceled: true)));

        Assert.Equal(filesBefore, _fileStore.ListFileNames().Count);
        Assert.Empty(StagingFiles());
        Assert.Single(await _attachments.ListAsync(_noteId));
    }

    [Fact]
    public void EditedName_PicksTheFirstFreeSuffix()
    {
        Assert.Equal("clip (edited)", RecordingEditService.EditedName("clip", []));
        Assert.Equal("clip (edited 2)", RecordingEditService.EditedName("clip", ["clip (edited)"]));
        Assert.Equal("clip (edited 3)", RecordingEditService.EditedName("clip", ["clip (edited)", "clip (edited 2)"]));
        Assert.Equal("demo (edited).mp4", RecordingEditService.EditedName("demo.mp4", []));
        Assert.Equal("demo (edited 2).nxrec", RecordingEditService.EditedName("demo.nxrec", ["demo (edited).nxrec"]));
        Assert.Equal("notes.v2 (edited)", RecordingEditService.EditedName("notes.v2", []));
    }

    [Fact]
    public void EditedName_LongOriginal_KeepsTheSuffixWithinTheTitleLimit()
    {
        var original = new string('a', AppConstants.MAX_TITLE_LENGTH) + AppConstants.RECORDING_EXTENSION;

        var first = RecordingEditService.EditedName(original, []);
        var second = RecordingEditService.EditedName(original, [first]);

        Assert.Equal(AppConstants.MAX_TITLE_LENGTH, first.Length);
        Assert.EndsWith(" (edited)" + AppConstants.RECORDING_EXTENSION, first, StringComparison.Ordinal);
        Assert.True(second.Length <= AppConstants.MAX_TITLE_LENGTH);
        Assert.EndsWith(" (edited 2)" + AppConstants.RECORDING_EXTENSION, second, StringComparison.Ordinal);
    }

    [Fact]
    public void ReserveEditedName_HoldsTheNameUntilReleased()
    {
        var service = NewService(() => null);

        using (var first = service.ReserveEditedName("Clip", ["Clip"]))
        using (var second = service.ReserveEditedName("Clip", ["Clip"]))
        {
            Assert.Equal("Clip (edited)", first.Name);
            Assert.Equal("Clip (edited 2)", second.Name);
        }

        using var again = service.ReserveEditedName("Clip", ["Clip"]);
        Assert.Equal("Clip (edited)", again.Name);
    }

    [Fact]
    public void EditableKinds_AndWhichNeedFfmpeg()
    {
        Attachment nxrec = new() { Kind = AttachmentKind.Recording, ContentType = AppConstants.RECORDING_CONTENT_TYPE };
        Attachment mp4 = new() { Kind = AttachmentKind.File, ContentType = AppConstants.MP4_CONTENT_TYPE };
        Attachment image = new() { Kind = AttachmentKind.Image, ContentType = "image/png" };
        Attachment other = new() { Kind = AttachmentKind.File, ContentType = "application/pdf" };

        Assert.True(RecordingEditService.IsEditableKind(nxrec));
        Assert.True(RecordingEditService.IsEditableKind(mp4));
        Assert.False(RecordingEditService.IsEditableKind(image));
        Assert.False(RecordingEditService.IsEditableKind(other));
        Assert.False(RecordingEditService.NeedsFfmpeg(nxrec));
        Assert.True(RecordingEditService.NeedsFfmpeg(mp4));
    }

    private RecordingEditService NewService(Func<string?> findFfmpeg) =>
        new(_fileStore,
            _attachments,
            new Mp4Cutter(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance),
            findFfmpeg,
            NullLogSink.Instance);

    private string[] StagingFiles() =>
        Directory.Exists(_environment.Paths.TempDirectory) ? Directory.GetFiles(_environment.Paths.TempDirectory) : [];

    private async Task<Attachment> AddNxrecAsync()
    {
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.RECORDING_EXTENSION);
        long size;
        await using (var staging = _fileStore.BeginWrite(storedName))
        {
            using (var writer = RecordingWriter.Create(staging.Stream, WIDTH, HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
            {
                for (var index = 0; index < FRAME_COUNT; index++)
                {
                    writer.WriteFrame(index * FRAME_SPACING_MS, [(byte)index, 1, 2, 3]);
                }

                writer.Complete(DURATION_MS);
            }

            size = await staging.CommitAsync();
        }

        return await _attachments.AddRecordingAsync(
            _noteId,
            "clip",
            new RecordingResult(storedName, size, WIDTH, HEIGHT, FRAME_COUNT, DURATION_MS, false, RecordingOutcome.Committed));
    }

    private async Task<Attachment> AddFakeMp4Async()
    {
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
        var size = await _fileStore.WriteAsync(storedName, new byte[] { 0, 0, 0, 8, (byte)'f', (byte)'t', (byte)'y', (byte)'p' });
        return await _attachments.AddRecordingAsync(
            _noteId, "demo.mp4", new RecordingResult(storedName, size, 320, 240, 0, DURATION_MS, false, RecordingOutcome.Committed));
    }

    private async Task<Attachment> AddRealMp4Async()
    {
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
        await TestFfmpeg.MakeClipAsync(
            _fileStore.GetFullPath(storedName), DURATION_MS / 1_000, 320, 240, 30, withAudio: true, fragmented: false, CancellationToken.None);
        return await _attachments.AddRecordingAsync(
            _noteId,
            "demo.mp4",
            new RecordingResult(storedName, _fileStore.GetSize(storedName), 320, 240, 0, DURATION_MS, false, RecordingOutcome.Committed));
    }
}
