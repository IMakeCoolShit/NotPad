using System.Text;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers note creation, opening and saving files, tab state, and the delete flow.</summary>
/// <remarks>
/// <para>
/// <b><c>DeleteAsync</c> is the important one.</b> "Persisted unless deleted from the UI" means
/// deleting has to be complete: no orphan rows, no orphan files, no half-deleted note. The tests
/// below check all three, and separately check that a file which has already vanished — deleted
/// by the user outside the app, or lost to a failed sync — does not stop the note from being
/// deleted. Failing there would tell the user the delete did not work when the database says it
/// did.
/// </para>
/// <para>
/// <c>CloseTabAsync_KeepsTheNote</c> is the other half of the same requirement, from the
/// opposite direction: closing a tab must never remove anything.
/// </para>
/// </remarks>
public sealed class NoteServiceTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly AttachmentRepository _attachments;
    private readonly AttachmentFileStore _fileStore;
    private readonly ManualClock _clock = new();
    private readonly NoteService _service;

    public NoteServiceTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _attachments = new AttachmentRepository(_environment.ConnectionFactory);
        _fileStore = new AttachmentFileStore(_environment.Paths, _environment.Log);

        _service = new NoteService(
            _notes,
            _attachments,
            new QuickNoteRepository(_environment.ConnectionFactory),
            _fileStore,
            _environment.Paths,
            new LanguageCatalog(),
            _environment.Log,
            new NoteVersionRepository(_environment.ConnectionFactory),
            _clock);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task CreateAsync_PersistsImmediatelyAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(AppConstants.UNTITLED_NOTE_TITLE, loaded.Title);
        Assert.Equal(AppConstants.DEFAULT_LANGUAGE_ID, loaded.LanguageId);
        Assert.True(loaded.IsOpen);
    }

    [Fact]
    public async Task CreateAsync_UnknownLanguage_FallsBackToPlaintextAsync()
    {
        var note = await _service.CreateAsync("thing", "not-a-language", CancellationToken.None);

        Assert.Equal(AppConstants.DEFAULT_LANGUAGE_ID, note.LanguageId);
    }

    [Fact]
    public async Task CreateAsync_SuccessiveNotes_GetIncreasingTabOrdersAsync()
    {
        var first = await _service.CreateAsync("first", cancellationToken: CancellationToken.None);
        var second = await _service.CreateAsync("second", cancellationToken: CancellationToken.None);
        var third = await _service.CreateAsync("third", cancellationToken: CancellationToken.None);

        Assert.True(first.TabOrder < second.TabOrder);
        Assert.True(second.TabOrder < third.TabOrder);
    }

    [Fact]
    public async Task CreateFromFileAsync_ReadsTheContentAndDetectsTheLanguageAsync()
    {
        var path = _environment.CreateScratchFile("script.py", "print('hello')\n"u8);

        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);

        Assert.Equal("print('hello')\n", note.Content);
        Assert.Equal("script.py", note.Title);
        Assert.Equal(Path.GetFullPath(path), note.LinkedFilePath);
        Assert.NotEqual(AppConstants.DEFAULT_LANGUAGE_ID, note.LanguageId);
    }

    [Fact]
    public async Task CreateFromFileAsync_Utf8Bom_IsDetectedAndNotIncludedInTheTextAsync()
    {
        byte[] bom = [0xEF, 0xBB, 0xBF];
        var withBom = bom.Concat(Encoding.UTF8.GetBytes("café")).ToArray();
        var path = _environment.CreateScratchFile("bom.txt", withBom);

        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);

        Assert.Equal("café", note.Content);
        Assert.Equal("utf-8", note.EncodingName);
    }

    [Fact]
    public async Task CreateFromFileAsync_MissingFile_ThrowsAsync()
    {
        var missing = Path.Combine(_environment.RootDirectory, "nope.txt");

        await Assert.ThrowsAsync<FileNotFoundException>(() => _service.CreateFromFileAsync(missing, CancellationToken.None));
    }

    [Fact]
    public async Task SaveContentAsync_UpdatesTheBodyAndTheCaretAsync()
    {
        var note = await _service.CreateAsync("note", cancellationToken: CancellationToken.None);

        await _service.SaveContentAsync(note.Id, "some prose", 4, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal("some prose", loaded.Content);
        Assert.Equal(4, loaded.CaretOffset);
    }

    [Fact]
    public async Task RenameAsync_BlankTitle_FallsBackToUntitledAsync()
    {
        var note = await _service.CreateAsync("named", cancellationToken: CancellationToken.None);

        await _service.RenameAsync(note.Id, "   ", CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(AppConstants.UNTITLED_NOTE_TITLE, loaded.Title);
    }

    [Fact]
    public async Task SetLanguageAsync_And_SetWordWrapAsync_PersistWithoutTouchingTheBodyAsync()
    {
        var note = await _service.CreateAsync("note", cancellationToken: CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "important text", 0, CancellationToken.None);

        await _service.SetWordWrapAsync(note.Id, true, CancellationToken.None);
        await _service.SetLanguageAsync(note.Id, "not-a-language", CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.True(loaded.WordWrap);
        Assert.Equal(AppConstants.DEFAULT_LANGUAGE_ID, loaded.LanguageId);
        Assert.Equal("important text", loaded.Content);
    }

    [Fact]
    public async Task CloseTabAsync_KeepsTheNoteAndItsAttachmentsAsync()
    {
        var note = await _service.CreateAsync("keeps existing", cancellationToken: CancellationToken.None);
        await AddAttachmentAsync(note.Id);

        await _service.CloseTabAsync(note.Id, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.False(loaded.IsOpen);
        Assert.Equal(1, await _attachments.CountForNoteAsync(note.Id, CancellationToken.None));
        Assert.Single(await _service.SearchAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task ReopenTabAsync_PutsAClosedNoteBackAtTheEndAsync()
    {
        var first = await _service.CreateAsync("first", cancellationToken: CancellationToken.None);
        var second = await _service.CreateAsync("second", cancellationToken: CancellationToken.None);

        await _service.CloseTabAsync(first.Id, CancellationToken.None);
        await _service.ReopenTabAsync(first.Id, CancellationToken.None);

        var tabs = await _service.RestoreOpenTabsAsync(CancellationToken.None);

        Assert.Equal(["second", "first"], tabs.Select(note => note.Title));
        Assert.Equal(2, tabs.Count);
        Assert.Contains(tabs, note => note.Id == second.Id);
    }

    [Fact]
    public async Task PersistTabOrderAsync_ReordersTheRestoredTabsAsync()
    {
        var first = await _service.CreateAsync("a", cancellationToken: CancellationToken.None);
        var second = await _service.CreateAsync("b", cancellationToken: CancellationToken.None);

        await _service.PersistTabOrderAsync([second.Id, first.Id], CancellationToken.None);

        var tabs = await _service.RestoreOpenTabsAsync(CancellationToken.None);

        Assert.Equal(["b", "a"], tabs.Select(note => note.Title));
    }

    [Fact]
    public async Task SaveToFileAsync_WritesTheFileAndBindsTheNoteToItAsync()
    {
        var note = await _service.CreateAsync("scratch", cancellationToken: CancellationToken.None);
        var path = Path.Combine(_environment.RootDirectory, "saved.txt");

        await _service.SaveToFileAsync(note.Id, path, "written by the test", new UTF8Encoding(false), CancellationToken.None);

        Assert.Equal("written by the test", await File.ReadAllTextAsync(path, CancellationToken.None));

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(Path.GetFullPath(path), loaded.LinkedFilePath);
        Assert.Equal("saved.txt", loaded.Title);
        Assert.Equal("written by the test", loaded.Content);
    }

    [Fact]
    public async Task SaveToFileAsync_Utf8FileWithoutAMark_StaysWithoutOneAsync()
    {
        var path = Path.Combine(_environment.RootDirectory, "deploy.sh");
        await File.WriteAllBytesAsync(path, "echo hi\n"u8.ToArray(), CancellationToken.None);
        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);

        await _service.SaveToFileAsync(note.Id, path, "echo bye\n", Encoding.GetEncoding(note.EncodingName), CancellationToken.None);

        Assert.Equal("echo bye\n"u8.ToArray(), await File.ReadAllBytesAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task SaveToFileAsync_Utf8FileWithAMark_KeepsItAsync()
    {
        var path = Path.Combine(_environment.RootDirectory, "marked.txt");
        await File.WriteAllBytesAsync(path, [0xEF, 0xBB, 0xBF, .. "old"u8], CancellationToken.None);
        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);

        await _service.SaveToFileAsync(note.Id, path, "new", Encoding.GetEncoding(note.EncodingName), CancellationToken.None);

        Assert.Equal([0xEF, 0xBB, 0xBF, .. "new"u8], await File.ReadAllBytesAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task SaveStreamedToFileAsync_NewFile_GetsNoMarkAsync()
    {
        var note = await _service.CreateAsync("scratch", cancellationToken: CancellationToken.None);
        var path = Path.Combine(_environment.RootDirectory, "streamed.txt");

        await _service.SaveStreamedToFileAsync(note.Id, path, writer => writer.Write("big"), Encoding.UTF8, CancellationToken.None);

        Assert.Equal("big"u8.ToArray(), await File.ReadAllBytesAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteAsync_RemovesTheNoteItsRowsAndItsFilesAsync()
    {
        var note = await _service.CreateAsync("doomed", cancellationToken: CancellationToken.None);
        var first = await AddAttachmentAsync(note.Id);
        var second = await AddAttachmentAsync(note.Id);

        Assert.True(_fileStore.Exists(first.FileName));
        Assert.True(_fileStore.Exists(second.FileName));

        await _service.DeleteAsync(note.Id, CancellationToken.None);

        Assert.Null(await _notes.GetAsync(note.Id, CancellationToken.None));
        Assert.Equal(0, await _attachments.CountForNoteAsync(note.Id, CancellationToken.None));
        Assert.False(_fileStore.Exists(first.FileName), "the bytes must actually be gone from disk, not just from the list");
        Assert.False(_fileStore.Exists(second.FileName));
        Assert.Empty(_fileStore.ListFileNames());
    }

    [Fact]
    public async Task DeleteAsync_AttachmentFileAlreadyMissing_StillDeletesTheNoteAsync()
    {
        var note = await _service.CreateAsync("doomed", cancellationToken: CancellationToken.None);
        var attachment = await AddAttachmentAsync(note.Id);

        // Simulate the file having been removed outside the app.
        File.Delete(_fileStore.GetFullPath(attachment.FileName));

        await _service.DeleteAsync(note.Id, CancellationToken.None);

        Assert.Null(await _notes.GetAsync(note.Id, CancellationToken.None));
        Assert.Empty(await _attachments.ListAllFileNamesAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DeleteAsync_RemovesTheCachedThumbnailAsync()
    {
        var note = await _service.CreateAsync("doomed", cancellationToken: CancellationToken.None);
        var attachment = await AddAttachmentAsync(note.Id);

        var thumbnailPath = _environment.Paths.GetThumbnailPath(attachment.Id);
        await File.WriteAllTextAsync(thumbnailPath, "pretend thumbnail", CancellationToken.None);

        await _service.DeleteAsync(note.Id, CancellationToken.None);

        Assert.False(File.Exists(thumbnailPath));
    }

    [Fact]
    public async Task DeleteAsync_LeavesOtherNotesAndTheirFilesAloneAsync()
    {
        var doomed = await _service.CreateAsync("doomed", cancellationToken: CancellationToken.None);
        var survivor = await _service.CreateAsync("survivor", cancellationToken: CancellationToken.None);

        await AddAttachmentAsync(doomed.Id);
        var kept = await AddAttachmentAsync(survivor.Id);

        await _service.DeleteAsync(doomed.Id, CancellationToken.None);

        Assert.NotNull(await _notes.GetAsync(survivor.Id, CancellationToken.None));
        Assert.True(_fileStore.Exists(kept.FileName));
        Assert.Single(_fileStore.ListFileNames());
    }

    [Fact]
    public async Task DeleteAsync_UnknownId_IsANoOpAsync()
    {
        await _service.DeleteAsync(Guid.NewGuid(), CancellationToken.None);
    }

    [Fact]
    public async Task SearchAsync_IsBoundedByThePageSizeAsync()
    {
        for (var index = 0; index < 5; index++)
        {
            await _service.CreateAsync($"note {index}", cancellationToken: CancellationToken.None);
        }

        var results = await _service.SearchAsync(null, CancellationToken.None);

        Assert.Equal(5, results.Count);
        Assert.True(results.Count <= AppConstants.NOTE_LIST_PAGE_SIZE);
    }

    [Fact]
    public async Task SaveContentAsync_ConcurrentWriterWon_KeepsTheLosingBufferAndSaysWhereAsync()
    {
        var note = await _service.CreateAsync("contested", cancellationToken: CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loaded);

        // The other instance writes first, moving updated_utc past what this caller expects.
        await _service.SaveContentAsync(
            note.Id, "the other instance's paragraph", 0, loaded.UpdatedUtc, CancellationToken.None);

        var result = await _service.SaveContentAsync(
            note.Id, "my paragraph, which must not evaporate", 0, loaded.UpdatedUtc, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.False(result.NoteWasDeleted);
        Assert.NotNull(result.ConflictFilePath);
        Assert.Equal(
            "my paragraph, which must not evaporate",
            await File.ReadAllTextAsync(result.ConflictFilePath, CancellationToken.None));

        var after = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(after);
        Assert.Equal("the other instance's paragraph", after.Content);

        // The next save replaces the winner's text in the row, so a copy of it is kept beside the loser's.
        var storedCopy = Assert.Single(
            Directory.GetFiles(_environment.Paths.ConflictsDirectory),
            path => !string.Equals(path, result.ConflictFilePath, StringComparison.Ordinal));
        Assert.Equal("the other instance's paragraph", await File.ReadAllTextAsync(storedCopy, CancellationToken.None));

        // The winner's timestamp comes back, so the next save is expected to succeed rather than
        // conflicting for ever and writing a file every time.
        var retry = await _service.SaveContentAsync(note.Id, "mine, second try", 0, result.UpdatedUtc, CancellationToken.None);
        Assert.True(retry.Applied);
    }

    [Fact]
    public async Task SaveContentAsync_NoteAlreadyDeleted_WritesNoConflictFileAsync()
    {
        var note = await _service.CreateAsync("doomed", cancellationToken: CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loaded);

        await _service.DeleteAsync(note.Id, CancellationToken.None);

        var result = await _service.SaveContentAsync(note.Id, "a keystroke in flight", 0, loaded.UpdatedUtc, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.True(result.NoteWasDeleted);
        Assert.Null(result.ConflictFilePath);
        Assert.Empty(Directory.GetFiles(_environment.Paths.ConflictsDirectory));
    }

    [Fact]
    public async Task SaveContentAsync_NoConcurrentWriter_AppliesAndReportsTheNewTimestampAsync()
    {
        var note = await _service.CreateAsync("uncontested", cancellationToken: CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loaded);

        var result = await _service.SaveContentAsync(note.Id, "typed", 3, loaded.UpdatedUtc, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Null(result.ConflictFilePath);
        Assert.True(result.UpdatedUtc > loaded.UpdatedUtc);
    }

    [Fact]
    public async Task RenameAsync_TitleLongerThanTheCap_IsTruncatedRatherThanStoredWholeAsync()
    {
        var note = await _service.CreateAsync("short", cancellationToken: CancellationToken.None);

        await _service.RenameAsync(note.Id, new string('x', AppConstants.MAX_TITLE_LENGTH + 50), CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(AppConstants.MAX_TITLE_LENGTH, loaded.Title.Length);
    }

    [Fact]
    public async Task RenameAsync_UnknownId_ThrowsAsync()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => _service.RenameAsync(Guid.NewGuid(), "nobody", CancellationToken.None));
    }

    [Fact]
    public async Task CreateAsync_WithoutATitle_IsAutomaticAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.True(loaded.TitleIsAuto);
    }

    [Fact]
    public async Task CreateAsync_WithATitle_IsNotAutomaticAsync()
    {
        var note = await _service.CreateAsync("named", cancellationToken: CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.False(loaded.TitleIsAuto);
    }

    [Fact]
    public async Task RenameAsync_BlankTitle_FollowsTheFirstLineAtOnceAsync()
    {
        var note = await _service.CreateAsync("Pinned", cancellationToken: CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "Groceries\nmilk", 0, CancellationToken.None);

        var result = await _service.RenameAsync(note.Id, string.Empty, expectedUpdatedUtc: default, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal("Groceries", result.Title);
        Assert.NotNull(loaded);
        Assert.Equal("Groceries", loaded.Title);
        Assert.True(loaded.TitleIsAuto);
    }

    [Fact]
    public async Task SaveContentAsync_AutomaticNote_TakesItsTitleFromTheFirstLineAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);

        var result = await _service.SaveContentAsync(note.Id, "Hello world\nmore", 0, note.UpdatedUtc, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal("Hello world", result.Title);
        Assert.NotNull(loaded);
        Assert.Equal("Hello world", loaded.Title);
    }

    [Fact]
    public async Task SaveContentAsync_AfterARename_KeepsTheRenameAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "Draft", 0, CancellationToken.None);

        await _service.RenameAsync(note.Id, "Sprint plan", CancellationToken.None);
        var result = await _service.SaveContentAsync(note.Id, "Goals for Q4", 0, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal("Sprint plan", result.Title);
        Assert.NotNull(loaded);
        Assert.Equal("Sprint plan", loaded.Title);
    }

    [Fact]
    public async Task SaveContentAsync_UnconditionalWrite_DerivesTheTitleAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);

        var first = await _service.SaveContentAsync(note.Id, "Groceries\nmilk", 0, CancellationToken.None);
        var second = await _service.SaveContentAsync(note.Id, "Groceries for Sunday\nmilk", 0, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal("Groceries", first.Title);
        Assert.Equal("Groceries for Sunday", second.Title);
        Assert.NotNull(loaded);
        Assert.Equal("Groceries for Sunday", loaded.Title);
    }

    [Fact]
    public async Task SaveContentAsync_Conflict_ReturnsTheWinnersTitleAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);

        await _service.SaveContentAsync(note.Id, "Winner's line", 0, note.UpdatedUtc, CancellationToken.None);
        var result = await _service.SaveContentAsync(note.Id, "Loser's line", 0, note.UpdatedUtc, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal("Winner's line", result.Title);
    }

    [Fact]
    public async Task SaveContentAsync_ExpectedTimestampInTheFuture_NeverWritesAnEarlierOneAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);

        // Another writer whose clock runs ahead stamped the row an hour from now.
        var future = DateTime.UtcNow.AddHours(1);
        await _service.SaveContentAsync(note.Id, "from the future", 0, CancellationToken.None);
        var stored = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(stored);
        await _notes.UpdateContentAsync(
            note.Id, "from the future", LineFunctionsWrite.Keep, 0, "from the future", stored.UpdatedUtc, future, NoteSnapshotRequest.None, CancellationToken.None);

        var result = await _service.SaveContentAsync(note.Id, "now", 0, future, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.True(result.UpdatedUtc > future);
    }

    [Fact]
    public async Task RenameAsync_BlankTitle_RestoresTheAutomaticTitleAsync()
    {
        var note = await _service.CreateAsync("named", cancellationToken: CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "First line", 0, CancellationToken.None);

        await _service.RenameAsync(note.Id, "   ", CancellationToken.None);
        var result = await _service.SaveContentAsync(note.Id, "First line again", 0, CancellationToken.None);

        Assert.Equal("First line again", result.Title);
    }

    [Fact]
    public async Task RenameAsync_WithAStaleExpectation_ReportsThatItDidNotHoldAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "someone else's edit", 0, CancellationToken.None);

        var stale = await _service.RenameAsync(note.Id, "mine", note.UpdatedUtc, CancellationToken.None);
        var current = await _service.RenameAsync(note.Id, "mine again", stale.UpdatedUtc, CancellationToken.None);

        Assert.False(stale.ExpectationHeld);
        Assert.Equal("mine", stale.Title);
        Assert.True(current.ExpectationHeld);
    }

    [Fact]
    public async Task RenameAsync_BlankTitleOnALinkedNote_KeepsTheFileNameAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);
        var path = Path.Combine(_environment.RootDirectory, "linked.txt");
        await _service.SaveToFileAsync(note.Id, path, "First line", new UTF8Encoding(false), CancellationToken.None);
        await _service.RenameAsync(note.Id, "Custom", CancellationToken.None);

        var result = await _service.RenameAsync(note.Id, "   ", expectedUpdatedUtc: default, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal("linked.txt", result.Title);
        Assert.NotNull(loaded);
        Assert.Equal("linked.txt", loaded.Title);
        Assert.False(loaded.TitleIsAuto);
    }

    [Fact]
    public async Task SaveContentAsync_ConflictFileCannotBeWritten_IsNotReportedAsADeletedNoteAsync()
    {
        var note = await _service.CreateAsync("contested", cancellationToken: CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "the other instance's paragraph", 0, note.UpdatedUtc, CancellationToken.None);

        // A file where the folder should be: every write into the folder fails.
        Directory.Delete(_environment.Paths.ConflictsDirectory, recursive: true);
        await File.WriteAllTextAsync(_environment.Paths.ConflictsDirectory, string.Empty, CancellationToken.None);

        var result = await _service.SaveContentAsync(note.Id, "mine", 0, note.UpdatedUtc, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Null(result.ConflictFilePath);
        Assert.False(result.NoteWasDeleted);
    }

    [Fact]
    public async Task SaveToFileAsync_ThenSaveContent_KeepsTheFileNameAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);
        var path = Path.Combine(_environment.RootDirectory, "bound.txt");

        await _service.SaveToFileAsync(note.Id, path, "first line", new UTF8Encoding(false), CancellationToken.None);
        var result = await _service.SaveContentAsync(note.Id, "A different first line", 0, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal("bound.txt", result.Title);
        Assert.NotNull(loaded);
        Assert.False(loaded.TitleIsAuto);
        Assert.Equal("bound.txt", loaded.Title);
    }

    [Fact]
    public async Task SetWordWrapAsync_LeavesTheBodyAloneAsync()
    {
        var note = await _service.CreateAsync("wrapped", cancellationToken: CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "irreplaceable prose", 0, CancellationToken.None);

        await _service.SetWordWrapAsync(note.Id, wordWrap: true, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.True(loaded.WordWrap);
        Assert.Equal("irreplaceable prose", loaded.Content);
    }

    [Fact]
    public async Task FindByLinkedPathAsync_ReopeningAFile_FindsTheNoteItAlreadyMadeAsync()
    {
        var path = _environment.CreateScratchFile("crash.log", "a stack trace"u8);

        var first = await _service.CreateFromFileAsync(path, CancellationToken.None);
        var found = await _service.FindByLinkedPathAsync(path, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(first.Id, found.Id);
    }

    [Fact]
    public async Task ReloadFromFileAsync_TakesTheFilesCurrentTextAndKeepsTheNoteIdAsync()
    {
        var path = _environment.CreateScratchFile("crash.log", "first version"u8);
        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);

        await File.WriteAllTextAsync(path, "second version", CancellationToken.None);

        var reloaded = await _service.ReloadFromFileAsync(note.Id, path, CancellationToken.None);

        Assert.Equal(note.Id, reloaded.Id);
        Assert.Equal("second version", reloaded.Content);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("second version", loaded.Content);
    }

    [Fact]
    public async Task SearchPageAsync_SecondPage_ReachesTheRowsThePanelCannotShowAsync()
    {
        for (var index = 0; index < AppConstants.NOTE_LIST_PAGE_SIZE + 5; index++)
        {
            await _service.CreateAsync($"note {index}", cancellationToken: CancellationToken.None);
        }

        var firstPage = await _service.SearchPageAsync(null, 0, CancellationToken.None);
        var secondPage = await _service.SearchPageAsync(null, AppConstants.NOTE_LIST_PAGE_SIZE, CancellationToken.None);

        Assert.Equal(AppConstants.NOTE_LIST_PAGE_SIZE, firstPage.Count);
        Assert.Equal(5, secondPage.Count);
        Assert.Equal(
            AppConstants.NOTE_LIST_PAGE_SIZE + 5,
            await _service.CountNotesAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task SaveContentAsync_WithFunctions_StoresTextAndFunctionsAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "a\nb", openTab: false, CancellationToken.None);
        var encoded = Encode("a\nb\nc", LineFunction.None, LineFunction.ToDo, LineFunction.Done);

        var result = await _service.SaveContentAsync(note.Id, "a\nb\nc", 0, note.UpdatedUtc, encoded, CancellationToken.None);

        Assert.True(result.Applied);
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("a\nb\nc", row?.Content);
        Assert.Equal(encoded, row?.LineFunctions);
    }

    [Fact]
    public async Task SaveContentAsync_FunctionOnly_BumpsTheRowAndMakesNoVersionAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);
        var encoded = Encode("task", LineFunction.ToDo);

        var result = await _service.SaveContentAsync(note.Id, "task", 0, note.UpdatedUtc, encoded, CancellationToken.None);

        Assert.True(result.Applied);
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal(encoded, row?.LineFunctions);
        Assert.Empty(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
    }

    [Fact]
    public async Task SaveContentAsync_OverloadsWithoutFunctions_LeaveThemAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);
        var encoded = Encode("task", LineFunction.ToDo);
        var saved = await _service.SaveContentAsync(note.Id, "task", 0, note.UpdatedUtc, encoded, CancellationToken.None);

        var conditional = await _service.SaveContentAsync(note.Id, "task", 1, saved.UpdatedUtc, CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "task", 2, CancellationToken.None);

        Assert.True(conditional.Applied);
        Assert.Equal(encoded, (await _notes.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task SaveToFileAsync_WithFunctions_StoresThemWithTheTextAndWritesTextOnlyAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "old", Encode("old", LineFunction.Done), openTab: false, CancellationToken.None);
        var path = Path.Combine(_environment.RootDirectory, "functions.txt");
        var encoded = Encode("a\nb", LineFunction.None, LineFunction.ToDo);

        await _service.SaveToFileAsync(note.Id, path, "a\nb", encoded, new UTF8Encoding(false), CancellationToken.None);

        Assert.Equal("a\nb", await File.ReadAllTextAsync(path, CancellationToken.None));
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("a\nb", row?.Content);
        Assert.Equal(encoded, row?.LineFunctions);
    }

    [Fact]
    public async Task SaveToFileAsync_WithoutFunctions_KeepsTheStoredOnesAsync()
    {
        var encoded = Encode("task", LineFunction.ToDo);
        var note = await _service.CreateWithContentAsync(null, "task", encoded, openTab: false, CancellationToken.None);
        var path = Path.Combine(_environment.RootDirectory, "kept.txt");

        await _service.SaveToFileAsync(note.Id, path, "task", new UTF8Encoding(false), CancellationToken.None);

        Assert.Equal(encoded, (await _notes.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task SaveContentAsync_StaleWithFunctions_WritesNeitherAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);

        var result = await _service.SaveContentAsync(
            note.Id, "other", 0, note.UpdatedUtc.AddSeconds(-5), Encode("other", LineFunction.ToDo), CancellationToken.None);

        Assert.False(result.Applied);
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("task", row?.Content);
        Assert.Null(row?.LineFunctions);
    }

    [Fact]
    public async Task TryRewriteAsync_WithFunctions_WritesBothAndKeepsTheOldInTheVersionAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "one", openTab: false, CancellationToken.None);
        var oldFunctions = Encode("one", LineFunction.ToDo);
        var saved = await _service.SaveContentAsync(note.Id, "one", 0, note.UpdatedUtc, oldFunctions, CancellationToken.None);
        var newFunctions = Encode("two", LineFunction.Done);

        var result = await _service.TryRewriteAsync(
            note.Id, "two", newFunctions, saved.UpdatedUtc, NoteVersionReason.BeforeRestore, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Applied, result.Outcome);
        Assert.Equal(newFunctions, (await _notes.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
        Assert.Equal(oldFunctions, (await _service.GetVersionAsync(version.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task TryRewriteAsync_WithoutFunctions_KeepsThemAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "one", openTab: false, CancellationToken.None);
        var encoded = Encode("one", LineFunction.ToDo);
        var saved = await _service.SaveContentAsync(note.Id, "one", 0, note.UpdatedUtc, encoded, CancellationToken.None);

        await _service.TryRewriteAsync(note.Id, "one\ntwo", saved.UpdatedUtc, NoteVersionReason.BeforeRestore, CancellationToken.None);

        Assert.Equal(encoded, (await _notes.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task ReloadFromFileAsync_LineInsertedAbove_MovesTheFunctionWithItsLineAsync()
    {
        var path = _environment.CreateScratchFile("functions.txt", "milk\neggs"u8);
        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);
        await SetFunctionsAsync(note.Id, LineFunction.ToDo, LineFunction.Done);
        await File.WriteAllTextAsync(path, "bread\nmilk\neggs", CancellationToken.None);

        var reloaded = await _service.ReloadFromFileAsync(note.Id, path, CancellationToken.None);

        LineFunction[] expected = [LineFunction.None, LineFunction.ToDo, LineFunction.Done];
        Assert.Equal(expected, Functions(reloaded.Content, reloaded.LineFunctions));
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal(expected, Functions(row!.Content, row.LineFunctions));
    }

    [Fact]
    public async Task ReloadFromFileAsync_LineRemoved_DropsItsFunctionAsync()
    {
        var path = _environment.CreateScratchFile("functions.txt", "milk\neggs"u8);
        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);
        await SetFunctionsAsync(note.Id, LineFunction.ToDo, LineFunction.Done);
        await File.WriteAllTextAsync(path, "eggs", CancellationToken.None);

        var reloaded = await _service.ReloadFromFileAsync(note.Id, path, CancellationToken.None);

        Assert.Equal([LineFunction.Done], Functions(reloaded.Content, reloaded.LineFunctions));
    }

    [Fact]
    public async Task ReloadFromFileAsync_VersionKeepsTheOldFunctionsAsync()
    {
        var path = _environment.CreateScratchFile("functions.txt", "milk"u8);
        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);
        var encoded = await SetFunctionsAsync(note.Id, LineFunction.ToDo);
        await File.WriteAllTextAsync(path, "bread", CancellationToken.None);

        await _service.ReloadFromFileAsync(note.Id, path, CancellationToken.None);

        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
        Assert.Equal(encoded, (await _service.GetVersionAsync(version.Id, CancellationToken.None))?.LineFunctions);
        Assert.Null((await _notes.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task RestoreVersionAsync_BringsTheFunctionsBackAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);
        var encoded = Encode("task", LineFunction.ToDo);
        var first = await _service.SaveContentAsync(note.Id, "task", 0, note.UpdatedUtc, encoded, CancellationToken.None);
        var saved = await _service.SaveContentAsync(note.Id, "changed", 0, first.UpdatedUtc, null, CancellationToken.None);
        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));

        var result = await _service.RestoreVersionAsync(note.Id, version.Id, saved.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Applied, result.Outcome);
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("task", row?.Content);
        Assert.Equal(encoded, row?.LineFunctions);
    }

    [Fact]
    public async Task RestoreVersionAsync_SameTextOtherFunctions_AppliesTheFunctionsAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);
        var encoded = Encode("task", LineFunction.ToDo);
        var first = await _service.SaveContentAsync(note.Id, "task", 0, note.UpdatedUtc, encoded, CancellationToken.None);
        var changed = await _service.SaveContentAsync(note.Id, "changed", 0, first.UpdatedUtc, null, CancellationToken.None);
        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
        var back = await _service.SaveContentAsync(note.Id, "task", 0, changed.UpdatedUtc, null, CancellationToken.None);

        var result = await _service.RestoreVersionAsync(note.Id, version.Id, back.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Applied, result.Outcome);
        Assert.Equal(encoded, (await _notes.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task RestoreVersionAsync_SameTextSameFunctions_IsNothingToChangeAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);
        var encoded = Encode("task", LineFunction.ToDo);
        var first = await _service.SaveContentAsync(note.Id, "task", 0, note.UpdatedUtc, encoded, CancellationToken.None);
        var saved = await _service.SaveContentAsync(note.Id, "changed", 0, first.UpdatedUtc, null, CancellationToken.None);
        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
        var restored = await _service.RestoreVersionAsync(note.Id, version.Id, saved.UpdatedUtc, CancellationToken.None);

        var again = await _service.RestoreVersionAsync(note.Id, version.Id, restored.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.NothingToChange, again.Outcome);
    }

    [Fact]
    public async Task RemoveTrailingTextAsync_KeepsFunctionsOnTheLinesThatStayAsync()
    {
        var note = await _service.CreateWithContentAsync("Inbox", "head", openTab: false, CancellationToken.None);
        var appended = await _service.AppendAsync(note.Id, "jot", CancellationToken.None);
        await SetFunctionsAsync(note.Id, LineFunction.ToDo, LineFunction.Done, LineFunction.None);
        var stored = await _notes.GetAsync(note.Id, CancellationToken.None);

        var result = await _service.RemoveTrailingTextAsync(note.Id, appended.Appended, stored!.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Applied, result.Outcome);
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("head", row?.Content);
        Assert.Equal([LineFunction.ToDo], Functions(row!.Content, row.LineFunctions));
    }

    [Fact]
    public async Task DeleteAsync_NoteWithFunctions_RemovesItAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);
        await SetFunctionsAsync(note.Id, LineFunction.ToDo);

        await _service.DeleteAsync(note.Id, CancellationToken.None);

        Assert.Null(await _notes.GetAsync(note.Id, CancellationToken.None));
    }

    [Fact]
    public async Task RestoreVersionAsync_SameTextOtherFunctions_KeepsTheReplacedFunctionsAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);
        var encoded = Encode("task", LineFunction.ToDo);
        var first = await _service.SaveContentAsync(note.Id, "task", 0, note.UpdatedUtc, encoded, CancellationToken.None);
        var changed = await _service.SaveContentAsync(note.Id, "changed", 0, first.UpdatedUtc, null, CancellationToken.None);
        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
        var current = Encode("task", LineFunction.Comment);
        var back = await _service.SaveContentAsync(note.Id, "task", 0, changed.UpdatedUtc, current, CancellationToken.None);

        var restored = await _service.RestoreVersionAsync(note.Id, version.Id, back.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Applied, restored.Outcome);
        var kept = (await _service.ListVersionsAsync(note.Id, CancellationToken.None))[0];
        Assert.Equal(NoteVersionReason.BeforeRestore, kept.Reason);
        var keptVersion = await _service.GetVersionAsync(kept.Id, CancellationToken.None);
        Assert.Equal("task", keptVersion?.Content);
        Assert.Equal(current, keptVersion?.LineFunctions);

        // And that version brings the replaced functions back.
        var again = await _service.RestoreVersionAsync(note.Id, kept.Id, restored.UpdatedUtc, CancellationToken.None);
        Assert.Equal(RewriteOutcome.Applied, again.Outcome);
        Assert.Equal(current, (await _notes.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task TrySaveLineFunctionsAsync_WritesFunctionsOnlyAndNoVersionAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);
        var encoded = Encode("task", LineFunction.ToDo);

        var stamp = await _service.TrySaveLineFunctionsAsync(note.Id, "task", encoded, note.UpdatedUtc, CancellationToken.None);

        Assert.NotNull(stamp);
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal(encoded, row?.LineFunctions);
        Assert.Equal(stamp, row?.UpdatedUtc);
        Assert.Empty(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
    }

    [Fact]
    public async Task TrySaveLineFunctionsAsync_RowChanged_ReturnsNullAndWritesNoConflictFileAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "task", openTab: false, CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "theirs", 0, note.UpdatedUtc, CancellationToken.None);

        var stamp = await _service.TrySaveLineFunctionsAsync(note.Id, "task", Encode("task", LineFunction.ToDo), note.UpdatedUtc, CancellationToken.None);

        Assert.Null(stamp);
        Assert.Null((await _notes.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
        Assert.False(Directory.Exists(_environment.Paths.ConflictsDirectory) && Directory.EnumerateFiles(_environment.Paths.ConflictsDirectory).Any());
    }

    [Fact]
    public async Task CreateWithContentAsync_WithFunctions_StoresThemAsync()
    {
        var encoded = Encode("a\nb", LineFunction.None, LineFunction.Done);

        var note = await _service.CreateWithContentAsync(null, "a\nb", encoded, openTab: false, CancellationToken.None);

        Assert.Equal(encoded, note.LineFunctions);
        Assert.Equal(encoded, (await _notes.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    private static string? Encode(string content, params LineFunction[] functions) =>
        LineFunctionCodec.Encode(LineFunctionCodec.SplitLines(content), functions);

    private static LineFunction[] Functions(string content, string? encoded)
    {
        var lines = LineFunctionCodec.SplitLines(content);
        return LineFunctionCodec.Decode(encoded, lines, out _) ?? new LineFunction[lines.Length];
    }

    /// <summary>Puts <paramref name="functions"/> on the note's current text and returns them encoded.</summary>
    private async Task<string?> SetFunctionsAsync(Guid id, params LineFunction[] functions)
    {
        var row = await _notes.GetAsync(id, CancellationToken.None);
        var encoded = Encode(row!.Content, functions);
        var result = await _service.SaveContentAsync(id, row.Content, 0, row.UpdatedUtc, encoded, CancellationToken.None);
        Assert.True(result.Applied);
        return encoded;
    }

    private async Task<Attachment> AddAttachmentAsync(Guid noteId)
    {
        var attachmentId = Guid.NewGuid();
        var fileName = FileNameSanitizer.CreateStoredName(attachmentId, AppConstants.PNG_EXTENSION);

        var byteSize = await _fileStore.WriteAsync(fileName, "pretend png bytes"u8.ToArray(), CancellationToken.None);

        Attachment attachment = new()
        {
            Id = attachmentId,
            NoteId = noteId,
            Kind = AttachmentKind.Image,
            DisplayName = "shot",
            FileName = fileName,
            ContentType = AppConstants.PNG_CONTENT_TYPE,
            ByteSize = byteSize,
            CreatedUtc = DateTime.UtcNow
        };

        await _attachments.InsertAsync(attachment, CancellationToken.None);
        return attachment;
    }

    [Fact]
    public async Task CreateFromFileAsync_LargeFile_IsFileBackedWithNoTextInTheDatabaseAsync()
    {
        // Just over the streaming threshold: the row must be created without the text, and the
        // encoding must still be read from the file so the editor can stream it correctly.
        var bytes = new byte[AppConstants.LARGE_TEXT_FILE_BYTES + 1024];
        Array.Fill(bytes, (byte)'a');
        var path = _environment.CreateScratchFile("huge.txt", bytes);

        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);

        Assert.Equal(string.Empty, note.Content);
        Assert.Equal(path, note.LinkedFilePath);
        Assert.Equal("utf-8", note.EncodingName);
    }

    [Fact]
    public async Task SaveContentAsync_RapidSaves_KeepAtMostOneVersionPerIntervalAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "v0", openTab: false, CancellationToken.None);
        var expected = note.UpdatedUtc;

        for (var i = 1; i <= 50; i++)
        {
            expected = (await _service.SaveContentAsync(note.Id, $"v{i}", 0, expected, CancellationToken.None)).UpdatedUtc;
        }

        var first = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
        Assert.Equal(NoteVersionReason.Autosave, first.Reason);

        _clock.Advance(TimeSpan.FromMinutes(AppConstants.NOTE_VERSION_INTERVAL_MINUTES + 1));
        await _service.SaveContentAsync(note.Id, "later", 0, expected, CancellationToken.None);

        var versions = await _service.ListVersionsAsync(note.Id, CancellationToken.None);
        Assert.Equal(2, versions.Count);
        Assert.Equal("v50", (await _service.GetVersionAsync(versions[0].Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task CreateInFolderAsync_PlacesNoteInFolderAsync()
    {
        var folder = await CreateFolderAsync("Work");

        var note = await _service.CreateInFolderAsync(folder, CancellationToken.None);
        var unfiled = await _service.CreateInFolderAsync(null, CancellationToken.None);

        Assert.Equal(folder, note.FolderId);
        Assert.Equal(folder, (await _notes.GetAsync(note.Id, CancellationToken.None))?.FolderId);
        Assert.Null(unfiled.FolderId);
        Assert.Null((await _notes.GetAsync(unfiled.Id, CancellationToken.None))?.FolderId);
    }

    [Fact]
    public async Task CreateInFolderAsync_FolderGone_LeavesUnfiledAsync()
    {
        var note = await _service.CreateInFolderAsync(Guid.NewGuid(), CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Null(note.FolderId);
        Assert.Null(loaded.FolderId);
    }

    [Fact]
    public async Task SetSpellCheckAsync_RoundTripsAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);
        Assert.True((await _notes.GetAsync(note.Id, CancellationToken.None))?.SpellCheck);
        _clock.Advance(TimeSpan.FromSeconds(1));

        await _service.SetSpellCheckAsync(note.Id, false, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.False(loaded.SpellCheck);
        Assert.True(loaded.UpdatedUtc > note.UpdatedUtc);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SetSpellCheckAsync(Guid.NewGuid(), true, CancellationToken.None));
    }

    [Fact]
    public async Task AppendAsync_ThreeJots_EachOnItsOwnLineAsync()
    {
        var note = await _service.CreateWithContentAsync("Inbox", "head", openTab: false, CancellationToken.None);

        await _service.AppendAsync(note.Id, "a", CancellationToken.None);
        await _service.AppendAsync(note.Id, "b\r\n", CancellationToken.None);
        var last = await _service.AppendAsync(note.Id, "- [ ] c", CancellationToken.None);

        Assert.True(last.Applied);
        Assert.Equal("head\na\nb\n- [ ] c\n", (await _notes.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task AppendAsync_DeletedNote_ReportsItAsync()
    {
        var result = await _service.AppendAsync(Guid.NewGuid(), "lost?", CancellationToken.None);

        Assert.False(result.Applied);
        Assert.True(result.NoteWasDeleted);
    }

    [Fact]
    public async Task AppendAsync_EmptyNote_ReportsNoSeparatorAsync()
    {
        var note = await _service.CreateWithContentAsync("Inbox", string.Empty, openTab: false, CancellationToken.None);

        var result = await _service.AppendAsync(note.Id, "jot", CancellationToken.None);

        Assert.Equal("jot\n", result.Appended);
        Assert.Equal("jot\n", (await _notes.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task AppendAsync_NoTrailingNewline_ReportsTheSeparatorAsync()
    {
        var note = await _service.CreateWithContentAsync("Inbox", "head", openTab: false, CancellationToken.None);

        var result = await _service.AppendAsync(note.Id, "jot", CancellationToken.None);

        Assert.Equal("\njot\n", result.Appended);
        Assert.Equal("head\njot\n", (await _notes.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task AppendAsync_TrailingNewline_ReportsNoSeparatorAsync()
    {
        var note = await _service.CreateWithContentAsync("Inbox", "head\n", openTab: false, CancellationToken.None);

        var result = await _service.AppendAsync(note.Id, "two\nlines", CancellationToken.None);

        Assert.Equal("two\nlines\n", result.Appended);
        Assert.Equal("head\ntwo\nlines\n", (await _notes.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task RemoveTrailingTextAsync_ExactTail_RemovesAndKeepsAVersionAsync()
    {
        var note = await _service.CreateWithContentAsync("Inbox", "head", openTab: false, CancellationToken.None);
        var appended = await _service.AppendAsync(note.Id, "jot", CancellationToken.None);

        var result = await _service.RemoveTrailingTextAsync(note.Id, appended.Appended, appended.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Applied, result.Outcome);
        Assert.Equal("head", (await _notes.GetAsync(note.Id, CancellationToken.None))?.Content);
        var version = (await _service.ListVersionsAsync(note.Id, CancellationToken.None))[0];
        Assert.Equal(NoteVersionReason.BeforeJotUndo, version.Reason);
        Assert.Equal("head\njot\n", (await _service.GetVersionAsync(version.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task RemoveTrailingTextAsync_TailChanged_IsStaleAndWritesNothingAsync()
    {
        var note = await _service.CreateWithContentAsync("Inbox", "head", openTab: false, CancellationToken.None);
        var appended = await _service.AppendAsync(note.Id, "jot", CancellationToken.None);
        await _service.AppendAsync(note.Id, "later", CancellationToken.None);
        var before = await _notes.GetAsync(note.Id, CancellationToken.None);
        var versionsBefore = (await _service.ListVersionsAsync(note.Id, CancellationToken.None)).Count;

        var result = await _service.RemoveTrailingTextAsync(note.Id, appended.Appended, appended.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Stale, result.Outcome);
        var after = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("head\njot\nlater\n", after?.Content);
        Assert.Equal(before?.UpdatedUtc, after?.UpdatedUtc);
        Assert.Equal(versionsBefore, (await _service.ListVersionsAsync(note.Id, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task RemoveTrailingTextAsync_NoteWrittenSinceTheAppend_IsStaleAsync()
    {
        // The user edits the jot's line and then types it back: the tail matches again, but the note was written since.
        var note = await _service.CreateWithContentAsync("Inbox", "head", openTab: false, CancellationToken.None);
        var appended = await _service.AppendAsync(note.Id, "done", CancellationToken.None);
        var stored = await _notes.GetAsync(note.Id, CancellationToken.None);
        await _service.SaveContentAsync(note.Id, stored!.Content, 0, stored.UpdatedUtc, CancellationToken.None);

        var result = await _service.RemoveTrailingTextAsync(note.Id, appended.Appended, appended.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Stale, result.Outcome);
        Assert.Equal("head\ndone\n", (await _notes.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task RemoveTrailingTextAsync_LinkedNote_IsRefusedAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);
        var path = Path.Combine(_environment.RootDirectory, "linked-jot.txt");
        await _service.SaveToFileAsync(note.Id, path, "head\njot\n", new UTF8Encoding(false), CancellationToken.None);

        var result = await _service.RemoveTrailingTextAsync(note.Id, "jot\n", expectedUpdatedUtc: null, CancellationToken.None);

        Assert.Equal(RewriteOutcome.LinkedFile, result.Outcome);
        Assert.Equal("head\njot\n", (await _notes.GetAsync(note.Id, CancellationToken.None))?.Content);
        Assert.Equal("head\njot\n", await File.ReadAllTextAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task RestoreVersionAsync_BringsTheTextBackAndKeepsTheCurrentAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "original", openTab: false, CancellationToken.None);
        var saved = await _service.SaveContentAsync(note.Id, "changed", 0, note.UpdatedUtc, CancellationToken.None);
        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));

        var result = await _service.RestoreVersionAsync(note.Id, version.Id, saved.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Applied, result.Outcome);
        Assert.Equal("original", (await _notes.GetAsync(note.Id, CancellationToken.None))?.Content);
        var versions = await _service.ListVersionsAsync(note.Id, CancellationToken.None);
        Assert.Equal(NoteVersionReason.BeforeRestore, versions[0].Reason);
        Assert.Equal("changed", (await _service.GetVersionAsync(versions[0].Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task RestoreVersionAsync_SameTextAsCurrent_IsNothingToChangeAndWritesNothingAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "original", openTab: false, CancellationToken.None);
        var saved = await _service.SaveContentAsync(note.Id, "changed", 0, note.UpdatedUtc, CancellationToken.None);
        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
        var restored = await _service.RestoreVersionAsync(note.Id, version.Id, saved.UpdatedUtc, CancellationToken.None);
        var versionsBefore = await _service.ListVersionsAsync(note.Id, CancellationToken.None);

        var again = await _service.RestoreVersionAsync(note.Id, version.Id, restored.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.NothingToChange, again.Outcome);
        Assert.Equal(restored.UpdatedUtc, again.UpdatedUtc);
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("original", row?.Content);
        Assert.Equal(restored.UpdatedUtc, row?.UpdatedUtc);
        Assert.Equal(versionsBefore.Count, (await _service.ListVersionsAsync(note.Id, CancellationToken.None)).Count);
    }

    [Fact]
    public async Task RestoreVersionAsync_CurrentTextTooLargeToKeep_RefusesAndKeepsTheTextAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "original", openTab: false, CancellationToken.None);
        var huge = new string('x', AppConstants.MAX_NOTE_VERSION_CHARS + 1);
        var saved = await _service.SaveContentAsync(note.Id, huge, 0, note.UpdatedUtc, CancellationToken.None);
        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));

        var result = await _service.RestoreVersionAsync(note.Id, version.Id, saved.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.TooLargeToKeep, result.Outcome);
        var row = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal(huge.Length, row?.Content.Length);
        Assert.Equal(saved.UpdatedUtc, row?.UpdatedUtc);
        Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
    }

    [Fact]
    public async Task TryRewriteAsync_NoteLinkedToAFile_RefusesAndLeavesRowAndFileAsync()
    {
        var note = await _service.CreateAsync(cancellationToken: CancellationToken.None);
        var path = Path.Combine(_environment.RootDirectory, "linked-todo.txt");
        await _service.SaveToFileAsync(note.Id, path, "- [ ] ship it", new UTF8Encoding(false), CancellationToken.None);
        var before = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(before);

        var result = await _service.TryRewriteAsync(
            note.Id, "- [x] ship it", before.UpdatedUtc, NoteVersionReason.BeforeTodoToggle, CancellationToken.None);

        Assert.Equal(RewriteOutcome.LinkedFile, result.Outcome);
        var after = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("- [ ] ship it", after?.Content);
        Assert.Equal(before.UpdatedUtc, after?.UpdatedUtc);
        Assert.Equal("- [ ] ship it", await File.ReadAllTextAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task RestoreVersionAsync_AfterABackwardClockStep_KeepsThePreRestoreVersionAsync()
    {
        // The clock runs hours ahead while the cap fills, then is corrected: the pre-restore copy carries the earliest
        // stamp of all, and must still survive the prune in the same write.
        var note = await _service.CreateWithContentAsync(null, "v0", openTab: false, CancellationToken.None);
        var expected = note.UpdatedUtc;
        for (var i = 1; i <= AppConstants.MAX_NOTE_VERSIONS_PER_NOTE + 2; i++)
        {
            _clock.Advance(TimeSpan.FromMinutes(AppConstants.NOTE_VERSION_INTERVAL_MINUTES + 1));
            expected = (await _service.SaveContentAsync(note.Id, $"v{i}", 0, expected, CancellationToken.None)).UpdatedUtc;
        }

        _clock.Advance(TimeSpan.FromDays(-1));
        var oldest = (await _service.ListVersionsAsync(note.Id, CancellationToken.None))[^1];

        var result = await _service.RestoreVersionAsync(note.Id, oldest.Id, expected, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Applied, result.Outcome);
        var versions = await _service.ListVersionsAsync(note.Id, CancellationToken.None);
        Assert.Equal(AppConstants.MAX_NOTE_VERSIONS_PER_NOTE, versions.Count);
        var kept = Assert.Single(versions, v => v.Reason == NoteVersionReason.BeforeRestore);
        Assert.Equal($"v{AppConstants.MAX_NOTE_VERSIONS_PER_NOTE + 2}", (await _service.GetVersionAsync(kept.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task RestoreVersionAsync_Stale_WritesNothingAndNoConflictFileAsync()
    {
        var note = await _service.CreateWithContentAsync(null, "original", openTab: false, CancellationToken.None);
        var saved = await _service.SaveContentAsync(note.Id, "changed", 0, note.UpdatedUtc, CancellationToken.None);
        await _service.SaveContentAsync(note.Id, "typed since", 0, saved.UpdatedUtc, CancellationToken.None);
        var version = (await _service.ListVersionsAsync(note.Id, CancellationToken.None))[^1];

        var result = await _service.RestoreVersionAsync(note.Id, version.Id, saved.UpdatedUtc, CancellationToken.None);

        Assert.Equal(RewriteOutcome.Stale, result.Outcome);
        Assert.Equal("typed since", (await _notes.GetAsync(note.Id, CancellationToken.None))?.Content);
        Assert.False(Directory.Exists(_environment.Paths.ConflictsDirectory) && Directory.EnumerateFiles(_environment.Paths.ConflictsDirectory).Any());
    }

    [Fact]
    public async Task ReloadFromFileAsync_KeepsThePreviousTextAsAVersionAsync()
    {
        var path = _environment.CreateScratchFile("reload.txt", "first version"u8);
        var note = await _service.CreateFromFileAsync(path, CancellationToken.None);
        await File.WriteAllTextAsync(path, "second version", CancellationToken.None);

        await _service.ReloadFromFileAsync(note.Id, path, CancellationToken.None);

        var version = Assert.Single(await _service.ListVersionsAsync(note.Id, CancellationToken.None));
        Assert.Equal(NoteVersionReason.BeforeFileReload, version.Reason);
        Assert.Equal("first version", (await _service.GetVersionAsync(version.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task FindByTitleAsync_IgnoresCaseAndSurroundingSpaceAsync()
    {
        var note = await _service.CreateWithContentAsync("Project Plan", "body", openTab: false, CancellationToken.None);

        Assert.Equal(note.Id, (await _service.FindByTitleAsync("  project PLAN ", CancellationToken.None))?.Id);
        Assert.Null(await _service.FindByTitleAsync("Project", CancellationToken.None));
    }

    [Fact]
    public async Task CreateWithContentAsync_GivenATitle_PinsItAsync()
    {
        var note = await _service.CreateWithContentAsync("Pinned", "first line", openTab: true, CancellationToken.None);

        await _service.SaveContentAsync(note.Id, "another first line", 0, note.UpdatedUtc, CancellationToken.None);

        var loaded = await _notes.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal("Pinned", loaded.Title);
        Assert.False(loaded.TitleIsAuto);
        Assert.True(loaded.IsOpen);
    }

    private async Task<Guid> CreateFolderAsync(string name)
    {
        var id = Guid.NewGuid();
        Assert.Equal(
            FolderWriteOutcome.Applied,
            await new NoteFolderRepository(_environment.ConnectionFactory).CreateAsync(id, name, DateTime.UtcNow, CancellationToken.None));
        return id;
    }
}
