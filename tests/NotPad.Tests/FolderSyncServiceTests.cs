using System.Text;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using NotPad.Core.Sync;
using Xunit;

namespace NotPad.Tests;

/// <summary>Folder sync end to end: a real note service over a throwaway database, mirrored into a temp folder.</summary>
/// <remarks>
/// <para>
/// <b>Data safety first.</b> Most of these tests exist to show what sync must never do: overwrite a file it did not
/// write, delete a file that changed, write outside its folder, recreate a vanished folder, or lose either side of
/// a conflict. The sync folder lives outside the data folder, as it must.
/// </para>
/// </remarks>
public sealed class FolderSyncServiceTests : IAsyncLifetime
{
    private static readonly UTF8Encoding _utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private readonly TestEnvironment _environment = new();
    private readonly string _syncRoot = Path.Combine(Path.GetTempPath(), "notpad-sync-tests", Guid.NewGuid().ToString("N"), "Notes");
    private readonly ManualClock _clock = new();
    private readonly NoteRepository _noteRows;
    private readonly SyncStateRepository _state;
    private readonly NoteService _notes;
    private readonly NoteFolderService _folders;
    private readonly FolderSyncService _sync;

    public FolderSyncServiceTests()
    {
        var connections = _environment.ConnectionFactory;
        _noteRows = new NoteRepository(connections);
        _state = new SyncStateRepository(connections);
        _notes = new NoteService(
            _noteRows,
            new AttachmentRepository(connections),
            new QuickNoteRepository(connections),
            new AttachmentFileStore(_environment.Paths, _environment.Log),
            _environment.Paths,
            new LanguageCatalog(),
            _environment.Log,
            new NoteVersionRepository(connections),
            _clock);

        var folderRows = new NoteFolderRepository(connections);
        _folders = new NoteFolderService(folderRows, _noteRows, _clock, _environment.Log);
        _sync = new FolderSyncService(
            _noteRows, _notes, _state, new AppMetaRepository(connections), _environment.Paths, _clock, _environment.Log, folderRows);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public async Task DisposeAsync()
    {
        await _sync.DisposeAsync();

        var testRoot = Path.GetDirectoryName(_syncRoot)!;
        if (Directory.Exists(testRoot))
        {
            foreach (var file in Directory.EnumerateFiles(testRoot, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            try
            {
                Directory.Delete(testRoot, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"FolderSyncServiceTests - cleanup skipped - Path={testRoot} Error={ex.GetType().Name}");
            }
        }

        _environment.Dispose();
    }

    [Fact]
    public async Task FirstPass_MirrorsEveryUnlinkedNoteAsMarkdownAsync()
    {
        await CreateNoteAsync("Alpha", "first body");
        await CreateNoteAsync("Beta", "second body");
        await EnableAsync();

        var report = await PassAsync();

        Assert.Equal(2, report.Written);
        Assert.Equal(SyncProblem.None, report.Problem);
        Assert.Equal("first body", ReadSynced("Alpha.md"));
        Assert.Equal("second body", ReadSynced("Beta.md"));
    }

    [Fact]
    public async Task FirstPass_SkipsFileLinkedNotesAsync()
    {
        await CreateNoteAsync("Plain", "plain");
        Note linked = new()
        {
            Title = "Linked",
            Content = "linked",
            LinkedFilePath = _environment.CreateScratchFile("linked.txt", "linked"u8),
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };
        await _noteRows.InsertAsync(linked, CancellationToken.None);
        await EnableAsync();

        var report = await PassAsync();

        Assert.Equal(1, report.Written);
        Assert.Equal(["Plain.md"], SyncedFiles());
        Assert.Null(await _state.GetAsync(linked.Id, Key, CancellationToken.None));
    }

    [Fact]
    public async Task NoteEdited_RewritesTheFileAsync()
    {
        var note = await CreateNoteAsync("Diary", "monday");
        await EnableAsync();
        await PassAsync();

        await EditNoteAsync(note.Id, "tuesday");
        var report = await PassAsync();

        Assert.Equal(1, report.Written);
        Assert.Equal("tuesday", ReadSynced("Diary.md"));
    }

    [Fact]
    public async Task FileEdited_ImportsIntoTheNoteWithASnapshotAsync()
    {
        var note = await CreateNoteAsync("Diary", "monday");
        await EnableAsync();
        await PassAsync();

        EditFile("Diary.md", "edited elsewhere");
        var report = await PassAsync();

        Assert.Equal(1, report.Imported);
        Assert.Equal("edited elsewhere", (await GetNoteAsync(note.Id)).Content);
        var version = Assert.Single(await _notes.ListVersionsAsync(note.Id, CancellationToken.None));
        Assert.Equal(NoteVersionReason.BeforeSyncImport, version.Reason);

        var quiet = await PassAsync();
        Assert.Equal(0, quiet.Written + quiet.Imported + quiet.Conflicts);
    }

    [Fact]
    public async Task BothEdited_KeepsTheNoteWritesTwoConflictCopiesAndMirrorsOursAsync()
    {
        var note = await CreateNoteAsync("Plan", "base");
        await EnableAsync();
        await PassAsync();

        await EditNoteAsync(note.Id, "ours");
        EditFile("Plan.md", "theirs");
        var report = await PassAsync();

        Assert.Equal(1, report.Conflicts);
        Assert.Equal("ours", (await GetNoteAsync(note.Id)).Content);
        Assert.Equal("ours", ReadSynced("Plan.md"));

        var syncCopy = Assert.Single(Directory.GetFiles(Path.Combine(_syncRoot, AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME)));
        Assert.Equal("theirs", File.ReadAllText(syncCopy));
        Assert.Equal(syncCopy, report.LastConflictPath);
        Assert.StartsWith("Plan (conflict ", Path.GetFileName(syncCopy), StringComparison.Ordinal);

        var dataCopy = Assert.Single(Directory.GetFiles(_environment.Paths.ConflictsDirectory, $"{note.Id:N}-*-sync.md"));
        Assert.Equal("theirs", File.ReadAllText(dataCopy));
    }

    [Fact]
    public async Task FileDeleted_IsRecreatedAndTheNoteIsKeptAsync()
    {
        var note = await CreateNoteAsync("Keep", "keep me");
        await EnableAsync();
        await PassAsync();

        File.Delete(SyncedPath("Keep.md"));
        var report = await PassAsync();

        Assert.Equal(1, report.Written);
        Assert.Equal("keep me", ReadSynced("Keep.md"));
        Assert.Equal("keep me", (await GetNoteAsync(note.Id)).Content);
    }

    [Fact]
    public async Task NoteDeleted_UnchangedFileIsDeletedAsync()
    {
        var note = await CreateNoteAsync("Gone", "bye");
        await EnableAsync();
        await PassAsync();

        await _notes.DeleteAsync(note.Id, CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(1, report.Deleted);
        Assert.False(File.Exists(SyncedPath("Gone.md")));
        Assert.Null(await _state.GetAsync(note.Id, Key, CancellationToken.None));
    }

    [Fact]
    public async Task NoteDeleted_ExternallyChangedFileIsKeptAsync()
    {
        var note = await CreateNoteAsync("Gone", "bye");
        await EnableAsync();
        await PassAsync();

        EditFile("Gone.md", "I edited this after the note was deleted");
        await _notes.DeleteAsync(note.Id, CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(0, report.Deleted);
        Assert.Equal("I edited this after the note was deleted", ReadSynced("Gone.md"));
        Assert.Null(await _state.GetAsync(note.Id, Key, CancellationToken.None));
    }

    [Fact]
    public async Task NoteRenamed_UnchangedFileIsMovedAsync()
    {
        var note = await CreateNoteAsync("Old name", "body");
        await EnableAsync();
        await PassAsync();

        await _notes.RenameAsync(note.Id, "New name", CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(1, report.Renamed);
        Assert.Equal(["New name.md"], SyncedFiles());
        Assert.Equal("body", ReadSynced("New name.md"));
    }

    [Fact]
    public async Task NoteRenamed_ChangedFileIsNotMovedAsync()
    {
        var note = await CreateNoteAsync("Old name", "body");
        await EnableAsync();
        await PassAsync();

        await _notes.RenameAsync(note.Id, "New name", CancellationToken.None);
        EditFile("Old name.md", "changed outside");
        var report = await PassAsync();

        Assert.Equal(0, report.Renamed);
        Assert.Equal("changed outside", ReadSynced("Old name.md"));
        Assert.False(File.Exists(SyncedPath("New name.md")));
        Assert.Equal("changed outside", (await GetNoteAsync(note.Id)).Content);
    }

    [Fact]
    public async Task FileFirstLineEdited_FileKeepsItsNameUntilTheNoteChangesAsync()
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        var note = await _notes.CreateWithContentAsync(null, "Shopping\nmilk", openTab: false, CancellationToken.None);
        await EnableAsync();
        await PassAsync();

        EditFile("Shopping.md", "Groceries\nmilk");
        await PassAsync();
        var quiet = await PassAsync();

        Assert.Equal("Groceries", (await GetNoteAsync(note.Id)).Title);
        Assert.Equal(0, quiet.Renamed);
        Assert.Equal(["Shopping.md"], SyncedFiles());

        // The editor saving the same text again: looked at, still not moved.
        EditFile("Shopping.md", "Groceries\nmilk");
        Assert.Equal(0, (await PassAsync()).Renamed);
        Assert.Equal(["Shopping.md"], SyncedFiles());

        await EditNoteAsync(note.Id, "Groceries\nmilk\neggs");
        await PassAsync();
        await PassAsync();

        Assert.Equal(["Groceries.md"], SyncedFiles());
        Assert.Equal("Groceries\nmilk\neggs", ReadSynced("Groceries.md"));
    }

    [Fact]
    public async Task TwoNotesSameTitle_GetDistinctFilesAsync()
    {
        await CreateNoteAsync("Same", "one");
        await CreateNoteAsync("Same", "two");
        await EnableAsync();

        await PassAsync();

        Assert.Equal(["Same (2).md", "Same.md"], SyncedFiles());
        Assert.Equal(["one", "two"], SyncedFiles().Select(ReadSynced).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task ExistingUnknownFile_IsNeverOverwrittenAsync()
    {
        Directory.CreateDirectory(_syncRoot);
        File.WriteAllText(SyncedPath("Plan.md"), "the user's own file");
        await CreateNoteAsync("Plan", "the note");
        await EnableAsync();

        await PassAsync();

        Assert.Equal("the user's own file", ReadSynced("Plan.md"));
        Assert.Equal("the note", ReadSynced("Plan (2).md"));
    }

    [Fact]
    public async Task ExistingIdenticalFile_IsAdoptedNotDuplicatedAsync()
    {
        Directory.CreateDirectory(_syncRoot);
        File.WriteAllText(SyncedPath("Plan.md"), "same words");
        var note = await CreateNoteAsync("Plan", "same words");
        await EnableAsync();

        var report = await PassAsync();

        Assert.Equal(0, report.Written);
        Assert.Equal(["Plan.md"], SyncedFiles());
        Assert.Equal("Plan.md", (await _state.GetAsync(note.Id, Key, CancellationToken.None))!.RelativePath);
    }

    [Theory]
    [InlineData("..\\..\\evil")]
    [InlineData("../x")]
    [InlineData("C:\\Windows\\evil")]
    [InlineData("/etc/passwd")]
    [InlineData("..")]
    public async Task TitleWithPathSegments_StaysInsideTheFolderAsync(string title)
    {
        await CreateNoteAsync(title, "payload");
        await EnableAsync();

        await PassAsync();

        var file = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(_syncRoot)!, "*", SearchOption.AllDirectories));
        Assert.Equal(_syncRoot, Path.GetDirectoryName(file));
        Assert.Equal("payload", File.ReadAllText(file));
    }

    [Fact]
    public async Task IllegalFileNameCharacters_AreReplacedAsync()
    {
        await CreateNoteAsync("a<b>:c\"d|e?f*g", "x");
        await EnableAsync();

        await PassAsync();

        Assert.Equal(["a_b__c_d_e_f_g.md"], SyncedFiles());
    }

    [Fact]
    public async Task InvalidUtf8File_IsLeftUntouchedAndNotImportedAsync()
    {
        var note = await CreateNoteAsync("Binary", "text");
        await EnableAsync();
        await PassAsync();

        byte[] invalid = [0x66, 0xC3, 0x28, 0xFF, 0xFE];
        File.WriteAllBytes(SyncedPath("Binary.md"), invalid);
        var report = await PassAsync();

        Assert.Equal(1, report.Skipped);
        Assert.Equal(1, report.Unsyncable);
        Assert.True(report.NeedsAttention);
        Assert.Equal(invalid, File.ReadAllBytes(SyncedPath("Binary.md")));
        Assert.Equal("text", (await GetNoteAsync(note.Id)).Content);
    }

    [Fact]
    public async Task NoteBeingEdited_ImportIsDeferredAsync()
    {
        var note = await CreateNoteAsync("Busy", "before");
        await EnableAsync();
        await PassAsync();

        EditFile("Busy.md", "from the file");
        _sync.IsNoteBeingEdited = id => id == note.Id;
        var deferred = await PassAsync();

        Assert.Equal(1, deferred.Skipped);
        Assert.Equal("before", (await GetNoteAsync(note.Id)).Content);
        Assert.Equal("from the file", ReadSynced("Busy.md"));

        _sync.IsNoteBeingEdited = _ => false;
        var imported = await PassAsync();

        Assert.Equal(1, imported.Imported);
        Assert.Equal("from the file", (await GetNoteAsync(note.Id)).Content);
    }

    [Fact]
    public async Task ImportRaceWithLocalSave_IsStaleAndRetriedAsync()
    {
        var note = await CreateNoteAsync("Race", "base");
        await EnableAsync();
        await PassAsync();

        EditFile("Race.md", "theirs");
        _sync.IsNoteBeingEdited = id =>
        {
            // The user saves in the instant between the pass reading the note and importing into it.
            EditNoteAsync(id, "ours").GetAwaiter().GetResult();
            return false;
        };
        var raced = await PassAsync();

        Assert.Equal(1, raced.Skipped);
        Assert.Equal(0, raced.Imported);
        Assert.Equal("ours", (await GetNoteAsync(note.Id)).Content);

        _sync.IsNoteBeingEdited = null;
        var retried = await PassAsync();

        Assert.Equal(1, retried.Conflicts);
        Assert.Equal("ours", ReadSynced("Race.md"));
        Assert.Equal("theirs", File.ReadAllText(retried.LastConflictPath!));
    }

    [Fact]
    public async Task FolderMissing_DoesNoIoAndReportsAsync()
    {
        await CreateNoteAsync("Note", "body");
        await EnableAsync();
        Directory.Delete(_syncRoot, recursive: true);

        var report = await PassAsync();

        Assert.Equal(SyncProblem.FolderMissing, report.Problem);
        Assert.Equal(0, report.Written);
        Assert.False(Directory.Exists(_syncRoot));
    }

    [Fact]
    public async Task RootDeletedMidPass_StopsWithoutRecreatingItAsync()
    {
        await CreateNoteAsync("One", "1");
        await CreateNoteAsync("Two", "2");
        await CreateNoteAsync("Three", "3");
        await EnableAsync();
        await PassAsync();

        EditFile("One.md", "1 edited");
        EditFile("Two.md", "2 edited");
        EditFile("Three.md", "3 edited");
        _sync.IsNoteBeingEdited = _ =>
        {
            if (Directory.Exists(_syncRoot))
            {
                Directory.Delete(_syncRoot, recursive: true);   // the drive is unplugged mid-pass
            }

            return false;
        };

        var report = await PassAsync();
        var next = await PassAsync();

        Assert.Equal(SyncProblem.FolderMissing, report.Problem);
        Assert.True(report.Imported <= 1);
        Assert.Equal(SyncProblem.FolderMissing, next.Problem);
        Assert.False(Directory.Exists(_syncRoot));
    }

    [Fact]
    public async Task ReadOnlyFile_IsNotOverwrittenAndRetriedAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;   // the read-only attribute does not stop a rename-over elsewhere
        }

        var note = await CreateNoteAsync("Locked", "v1");
        await EnableAsync();
        await PassAsync();

        File.SetAttributes(SyncedPath("Locked.md"), FileAttributes.ReadOnly);
        await EditNoteAsync(note.Id, "v2");
        var blocked = await PassAsync();

        Assert.Equal(1, blocked.Errors);
        Assert.Equal("v1", ReadSynced("Locked.md"));
        Assert.Equal("v2", (await GetNoteAsync(note.Id)).Content);

        File.SetAttributes(SyncedPath("Locked.md"), FileAttributes.Normal);
        var retried = await PassAsync();

        Assert.Equal(1, retried.Written);
        Assert.Equal("v2", ReadSynced("Locked.md"));
    }

    [Fact]
    public async Task ConflictOnAReadOnlyFile_CopiesTheirsOnceNotOnEveryPassAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;   // the read-only attribute does not stop a rename-over elsewhere
        }

        var note = await CreateNoteAsync("Stuck", "base");
        await EnableAsync();
        await PassAsync();

        await EditNoteAsync(note.Id, "ours");
        EditFile("Stuck.md", "theirs");
        File.SetAttributes(SyncedPath("Stuck.md"), FileAttributes.ReadOnly);

        var first = await PassAsync();
        var second = await PassAsync();
        var third = await PassAsync();

        Assert.Equal(1, first.Conflicts);
        Assert.Equal(1, first.Errors);
        Assert.Equal(0, second.Conflicts + third.Conflicts);
        Assert.Equal(1, second.Errors);
        Assert.Single(Directory.GetFiles(Path.Combine(_syncRoot, AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME)));
        Assert.Single(Directory.GetFiles(_environment.Paths.ConflictsDirectory, $"{note.Id:N}-*-sync.md"));
        Assert.Equal("theirs", ReadSynced("Stuck.md"));

        File.SetAttributes(SyncedPath("Stuck.md"), FileAttributes.Normal);
        var unblocked = await PassAsync();

        Assert.Equal(1, unblocked.Written);
        Assert.Equal("ours", ReadSynced("Stuck.md"));
        Assert.Equal("ours", (await GetNoteAsync(note.Id)).Content);
    }

    [Fact]
    public async Task ImportIntoANoteTooLargeToKeep_KeepsBothSidesAsAConflictAsync()
    {
        var large = new string('n', AppConstants.MAX_NOTE_VERSION_CHARS + 1);
        var note = await CreateNoteAsync("Large", large);
        await EnableAsync();
        await PassAsync();

        EditFile("Large.md", "theirs");
        var report = await PassAsync();

        Assert.Equal(0, report.Imported);
        Assert.Equal(1, report.Conflicts);
        Assert.Equal(large, (await GetNoteAsync(note.Id)).Content);
        Assert.Equal(large, ReadSynced("Large.md"));
        var copy = Assert.Single(Directory.GetFiles(Path.Combine(_syncRoot, AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME)));
        Assert.Equal("theirs", File.ReadAllText(copy));
    }

    [Fact]
    public async Task LoadAsync_AfterConfigure_KeepsTheAppliedChoiceAsync()
    {
        await EnableAsync();
        await new AppMetaRepository(_environment.ConnectionFactory).SetJsonAsync(
            AppConstants.META_KEY_SYNC_PREFERENCES, new SyncPreferences { Enabled = false }, CancellationToken.None);

        await _sync.LoadAsync(CancellationToken.None);

        Assert.True(_sync.Preferences.Enabled);
        Assert.Equal(Path.GetFullPath(_syncRoot), _sync.Preferences.FolderPath);
    }

    [Fact]
    public async Task NoteDeleted_AdoptedFileIsKeptAndForgottenAsync()
    {
        Directory.CreateDirectory(_syncRoot);
        File.WriteAllText(SyncedPath("Todo.md"), "same text", _utf8);   // the user's own file, already there
        var note = await CreateNoteAsync("Todo", "same text");
        await EnableAsync();
        await PassAsync();
        Assert.True((await _state.GetAsync(note.Id, Key, CancellationToken.None))?.Adopted);

        await _notes.DeleteAsync(note.Id, CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(0, report.Deleted);
        Assert.Equal("same text", ReadSynced("Todo.md"));
        Assert.Null(await _state.GetAsync(note.Id, Key, CancellationToken.None));
    }

    [Fact]
    public async Task IdenticalFileBoundToAnotherNote_IsNotAdoptedAsync()
    {
        Directory.CreateDirectory(_syncRoot);
        var boundPath = SyncedPath("Shared.md");
        File.WriteAllText(boundPath, "shared", _utf8);
        Note linked = new()
        {
            Title = "Shared.md",
            Content = "shared",
            LinkedFilePath = boundPath,
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };
        await _noteRows.InsertAsync(linked, CancellationToken.None);
        var note = await CreateNoteAsync("Shared", "shared");
        await EnableAsync();

        await PassAsync();

        var row = await _state.GetAsync(note.Id, Key, CancellationToken.None);
        Assert.NotNull(row);
        Assert.NotEqual("Shared.md", row.RelativePath);
        Assert.False(row.Adopted);
        Assert.Equal("shared", File.ReadAllText(boundPath, _utf8));
    }

    [Fact]
    public async Task MirroredFileBoundToAnotherNote_IsNotOverwrittenAndTheNoteGetsANewFileAsync()
    {
        var note = await CreateNoteAsync("Shared", "shared");
        await EnableAsync();
        await PassAsync();
        Note linked = new()
        {
            Title = "Shared.md",
            Content = "shared",
            LinkedFilePath = SyncedPath("Shared.md"),
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };
        await _noteRows.InsertAsync(linked, CancellationToken.None);

        await EditNoteAsync(note.Id, "edited in the synced note");
        await PassAsync();
        await PassAsync();

        Assert.Equal("shared", ReadSynced("Shared.md"));
        Assert.Equal("edited in the synced note", ReadSynced("Shared (2).md"));
        Assert.Equal("Shared (2).md", (await _state.GetAsync(note.Id, Key, CancellationToken.None))?.RelativePath);
    }

    [Fact]
    public async Task OrphanFileBoundToAnotherNote_IsKeptAsync()
    {
        var note = await CreateNoteAsync("Shared", "shared");
        await EnableAsync();
        await PassAsync();
        Note linked = new()
        {
            Title = "Shared.md",
            Content = "shared",
            LinkedFilePath = SyncedPath("Shared.md"),
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };
        await _noteRows.InsertAsync(linked, CancellationToken.None);

        await _notes.DeleteAsync(note.Id, CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(0, report.Deleted);
        Assert.Equal("shared", ReadSynced("Shared.md"));
        Assert.Null(await _state.GetAsync(note.Id, Key, CancellationToken.None));
    }

    [Fact]
    public async Task FindMappedNoteAsync_FindsTheNoteOfAMirroredFileOnlyAsync()
    {
        var note = await CreateNoteAsync("Mapped", "body");
        await EnableAsync();
        await PassAsync();

        Assert.Equal(note.Id, await _sync.FindMappedNoteAsync(SyncedPath("mapped.MD"), CancellationToken.None));
        Assert.Null(await _sync.FindMappedNoteAsync(SyncedPath("Other.md"), CancellationToken.None));
        Assert.Null(await _sync.FindMappedNoteAsync(_environment.CreateScratchFile("Mapped.md", "body"u8), CancellationToken.None));
    }

    [Fact]
    public async Task TitlesDifferingOnlyInNonAsciiCase_NeverShareAFileAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;   // case-sensitive file systems keep the two names apart anyway
        }

        var first = await CreateNoteAsync("\u00DCber", "same");
        var second = await CreateNoteAsync("\u00FCber", "same");
        await EnableAsync();

        await PassAsync();

        var firstRow = await _state.GetAsync(first.Id, Key, CancellationToken.None);
        var secondRow = await _state.GetAsync(second.Id, Key, CancellationToken.None);
        Assert.NotNull(firstRow);
        Assert.NotNull(secondRow);
        Assert.False(string.Equals(firstRow.RelativePath, secondRow.RelativePath, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task LongTitleEndingInAnEmoji_KeepsOneFileOverPassesAsync()
    {
        var note = await CreateNoteAsync(new string('x', 119) + "\U0001F600", "body");
        await EnableAsync();

        await PassAsync();
        await PassAsync();

        var file = Assert.Single(SyncedFiles());
        Assert.Equal(file, (await _state.GetAsync(note.Id, Key, CancellationToken.None))?.RelativePath);
    }

    [Fact]
    public async Task NonAsciiTitle_AfterTheMappingIsLost_AdoptsItsOwnFileAsync()
    {
        var note = await CreateNoteAsync("\u00DCber", "body");
        await EnableAsync();
        await PassAsync();
        await _state.DeleteAsync(note.Id, Key, CancellationToken.None);

        await PassAsync();

        Assert.Equal(["\u00DCber.md"], SyncedFiles());
        Assert.Equal("\u00DCber.md", (await _state.GetAsync(note.Id, Key, CancellationToken.None))?.RelativePath);
    }

    [Fact]
    public async Task SwitchingFolderAwayAndBack_KeepsSyncWrittenFilesAsSyncsOwnAsync()
    {
        var note = await CreateNoteAsync("Roundtrip", "body");
        await EnableAsync();
        await PassAsync();

        var second = Path.Combine(Path.GetDirectoryName(_syncRoot)!, "Second");
        await _sync.ConfigureAsync(new() { Enabled = true, FolderPath = second }, CancellationToken.None);
        await PassAsync();
        await EnableAsync();
        await PassAsync();

        Assert.False((await _state.GetAsync(note.Id, Key, CancellationToken.None))?.Adopted);
        await _notes.DeleteAsync(note.Id, CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(1, report.Deleted);
        Assert.False(File.Exists(SyncedPath("Roundtrip.md")));
    }

    [Fact]
    public async Task Loop_RunsNoPassUntilAllowedAsync()
    {
        await CreateNoteAsync("Held", "body");
        await EnableAsync();
        var finished = new TaskCompletionSource<FolderSyncReport>(TaskCreationOptions.RunContinuationsAsynchronously);
        _sync.PassCompleted += (_, report) => finished.TrySetResult(report);

        _sync.Start();
        await Task.Delay(300);
        Assert.False(finished.Task.IsCompleted);
        Assert.False(File.Exists(SyncedPath("Held.md")));

        _sync.AllowPasses();
        var first = await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, first.Written);
        Assert.True(File.Exists(SyncedPath("Held.md")));
    }

    [Fact]
    public async Task RequestPass_AfterDispose_IsIgnoredAsync()
    {
        await _sync.DisposeAsync();

        var exception = Record.Exception(_sync.RequestPass);

        Assert.Null(exception);
    }

    [Fact]
    public async Task HugeFile_IsSkippedAndLeftUntouchedAsync()
    {
        var note = await CreateNoteAsync("Huge", "small");
        await EnableAsync();
        await PassAsync();

        using (var stream = File.OpenWrite(SyncedPath("Huge.md")))
        {
            stream.SetLength(AppConstants.MAX_SYNC_FILE_BYTES + 1L);
        }

        await EditNoteAsync(note.Id, "edited");
        var report = await PassAsync();

        Assert.Equal(1, report.Skipped);
        Assert.Equal(AppConstants.MAX_SYNC_FILE_BYTES + 1L, new FileInfo(SyncedPath("Huge.md")).Length);
        Assert.Equal("edited", (await GetNoteAsync(note.Id)).Content);
    }

    [Fact]
    public async Task ConfigureAsync_FolderInsideDataRoot_IsRefusedAsync()
    {
        var inside = Path.Combine(_environment.RootDirectory, "sync");
        var around = Path.GetDirectoryName(_environment.RootDirectory)!;

        var insideError = await Assert.ThrowsAsync<SyncConfigurationException>(
            () => _sync.ConfigureAsync(new() { Enabled = true, FolderPath = inside }, CancellationToken.None));
        var aroundError = await Assert.ThrowsAsync<SyncConfigurationException>(
            () => _sync.ConfigureAsync(new() { Enabled = true, FolderPath = around }, CancellationToken.None));

        Assert.Equal(SyncProblem.FolderInsideDataRoot, insideError.Problem);
        Assert.Equal(SyncProblem.FolderInsideDataRoot, aroundError.Problem);
        Assert.False(_sync.Preferences.Enabled);
        Assert.False(Directory.Exists(inside));
    }

    [Fact]
    public async Task ConfigureAsync_ChangingFolder_KeepsOldMappingAndOldFilesAsync()
    {
        var note = await CreateNoteAsync("Moving", "body");
        await EnableAsync();
        await PassAsync();

        var second = Path.Combine(Path.GetDirectoryName(_syncRoot)!, "Second");
        await _sync.ConfigureAsync(new() { Enabled = true, FolderPath = second }, CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(1, report.Written);
        Assert.Equal("body", File.ReadAllText(Path.Combine(second, "Moving.md")));
        Assert.Equal("body", ReadSynced("Moving.md"));
        Assert.NotNull(await _state.GetAsync(note.Id, FolderSyncService.FolderKey(second), CancellationToken.None));
        Assert.NotNull(await _state.GetAsync(note.Id, Key, CancellationToken.None));   // kept for a switch back
    }

    [Fact]
    public async Task Pass_IsBoundedAndReportsHasMoreAsync()
    {
        for (var index = 0; index < AppConstants.MAX_SYNC_NOTES_PER_PASS + 5; index++)
        {
            await CreateNoteAsync($"Note {index}", $"body {index}");
        }

        await EnableAsync();

        var first = await PassAsync();
        Assert.Equal(AppConstants.MAX_SYNC_NOTES_PER_PASS, first.Written);
        Assert.True(first.HasMore);

        var passes = 1;
        var last = first;
        while (last.HasMore && passes < 5)
        {
            last = await PassAsync();
            passes++;
        }

        Assert.False(last.HasMore);
        Assert.Equal(AppConstants.MAX_SYNC_NOTES_PER_PASS + 5, SyncedFiles().Count);
    }

    [Fact]
    public async Task Bom_FileIsDecodedWithoutTheMarkAsync()
    {
        var note = await CreateNoteAsync("Bom", "plain");
        await EnableAsync();
        await PassAsync();

        File.WriteAllText(SyncedPath("Bom.md"), "with a mark", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var report = await PassAsync();

        Assert.Equal(1, report.Imported);
        Assert.Equal("with a mark", (await GetNoteAsync(note.Id)).Content);
    }

    [Fact]
    public async Task Disabled_ReportsDisabledAndWritesNothingAsync()
    {
        await CreateNoteAsync("Note", "body");

        var report = await PassAsync();

        Assert.Equal(SyncProblem.Disabled, report.Problem);
        Assert.False(Directory.Exists(_syncRoot));
    }

    [Fact]
    public async Task FolderNote_IsMirroredIntoSubdirectoryAsync()
    {
        var note = await CreateNoteAsync("Report", "q3");
        var folder = await CreateFolderAsync("Work");
        await _folders.MoveNoteAsync(note.Id, folder, CancellationToken.None);
        await EnableAsync();

        await PassAsync();

        Assert.Equal([Path.Combine("Work", "Report.md")], SyncedFiles());
    }

    [Fact]
    public async Task MovedNote_UnchangedFile_MovesToNewSubdirectoryAsync()
    {
        var note = await CreateNoteAsync("Report", "q3");
        await EnableAsync();
        await PassAsync();

        await _folders.MoveNoteAsync(note.Id, await CreateFolderAsync("Work"), CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(1, report.Renamed);
        Assert.Equal([Path.Combine("Work", "Report.md")], SyncedFiles());
    }

    [Fact]
    public async Task MovedNote_ChangedFile_IsNotMovedAsync()
    {
        var note = await CreateNoteAsync("Report", "q3");
        await EnableAsync();
        await PassAsync();

        await _folders.MoveNoteAsync(note.Id, await CreateFolderAsync("Work"), CancellationToken.None);
        EditFile("Report.md", "q4 from outside");
        var report = await PassAsync();

        Assert.Equal(0, report.Renamed);
        Assert.Equal(["Report.md"], SyncedFiles());
        Assert.Equal("q4 from outside", (await GetNoteAsync(note.Id)).Content);
    }

    [Fact]
    public async Task FolderRenamed_FilesFollowOverPassesAsync()
    {
        var note = await CreateNoteAsync("Report", "q3");
        var folder = await CreateFolderAsync("Work");
        await _folders.MoveNoteAsync(note.Id, folder, CancellationToken.None);
        await EnableAsync();
        await PassAsync();

        await _folders.RenameAsync(folder, "Office", CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(1, report.Renamed);
        Assert.Equal([Path.Combine("Office", "Report.md")], SyncedFiles());
        Assert.True(Directory.Exists(Path.Combine(_syncRoot, "Work")));   // directories are never deleted
    }

    [Fact]
    public async Task FolderDeleted_FilesMoveToRootAndNotesKeptAsync()
    {
        var note = await CreateNoteAsync("Report", "q3");
        var folder = await CreateFolderAsync("Work");
        await _folders.MoveNoteAsync(note.Id, folder, CancellationToken.None);
        await EnableAsync();
        await PassAsync();

        await _folders.DeleteAsync(folder, CancellationToken.None);
        var report = await PassAsync();

        Assert.Equal(1, report.Renamed);
        Assert.Equal(["Report.md"], SyncedFiles());
        Assert.Equal("q3", (await GetNoteAsync(note.Id)).Content);
    }

    [Theory]
    [InlineData("..", "_")]
    [InlineData(".notpad-conflicts", "_.notpad-conflicts")]
    [InlineData("CON", "_CON")]
    [InlineData("a/b", "a_b")]
    [InlineData("a\\b", "a_b")]
    public async Task FolderNameWithDotsAndReserved_StaysInsideRootAsync(string folderName, string expectedDirectory)
    {
        var note = await CreateNoteAsync("Inside", "body");
        var folderId = Guid.NewGuid();
        await InsertFolderRawAsync(folderId, folderName);
        await _noteRows.SetFolderAsync(note.Id, folderId, CancellationToken.None);
        await EnableAsync();

        await PassAsync();

        Assert.Equal([Path.Combine(expectedDirectory, "Inside.md")], SyncedFiles());
    }

    [Fact]
    public async Task UnknownFileInSubfolder_IsIgnoredAsync()
    {
        var stranger = Path.Combine(_syncRoot, "Other", "stranger.md");
        Directory.CreateDirectory(Path.GetDirectoryName(stranger)!);
        File.WriteAllText(stranger, "not a note");
        await EnableAsync();

        var report = await PassAsync();

        Assert.Equal(0, report.Written + report.Imported);
        Assert.Equal(0, await _noteRows.CountAsync(null, CancellationToken.None));
        Assert.Equal("not a note", File.ReadAllText(stranger));
    }

    private string Key => FolderSyncService.FolderKey(_syncRoot);

    private Task EnableAsync() => _sync.ConfigureAsync(new() { Enabled = true, FolderPath = _syncRoot }, CancellationToken.None);

    private Task<FolderSyncReport> PassAsync() => _sync.RunPassNowAsync(CancellationToken.None);

    private async Task<Note> CreateNoteAsync(string title, string content)
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        return await _notes.CreateWithContentAsync(title, content, openTab: false, CancellationToken.None);
    }

    private async Task EditNoteAsync(Guid id, string content)
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        await _notes.SaveContentAsync(id, content, 0, CancellationToken.None);
    }

    [Fact]
    public async Task FileEdited_ImportRemapsLineFunctionsByLineTextAsync()
    {
        var note = await CreateNoteAsync("Tasks", "milk\neggs");
        await SetFunctionsAsync(note.Id, LineFunction.ToDo, LineFunction.Done);
        await EnableAsync();
        await PassAsync();

        EditFile("Tasks.md", "bread\nmilk\neggs");
        var report = await PassAsync();

        Assert.Equal(1, report.Imported);
        var row = await GetNoteAsync(note.Id);
        Assert.Equal("bread\nmilk\neggs", row.Content);
        Assert.Equal([LineFunction.None, LineFunction.ToDo, LineFunction.Done], Functions(row.Content, row.LineFunctions));
    }

    [Fact]
    public async Task FileEdited_EditedLineLosesItsFunctionAsync()
    {
        var note = await CreateNoteAsync("Tasks", "milk\neggs");
        await SetFunctionsAsync(note.Id, LineFunction.ToDo, LineFunction.Done);
        await EnableAsync();
        await PassAsync();

        EditFile("Tasks.md", "oat milk\neggs");
        await PassAsync();

        var row = await GetNoteAsync(note.Id);
        Assert.Equal([LineFunction.None, LineFunction.Done], Functions(row.Content, row.LineFunctions));
    }

    [Fact]
    public async Task NoteWithFunctions_WritesTheTextOnlyAsync()
    {
        var note = await CreateNoteAsync("Tasks", "milk\neggs");
        await SetFunctionsAsync(note.Id, LineFunction.ToDo, LineFunction.Comment);
        await EnableAsync();

        await PassAsync();

        Assert.Equal("milk\neggs", ReadSynced("Tasks.md"));
    }

    [Fact]
    public async Task FunctionOnlyChange_DoesNotRewriteTheFileAsync()
    {
        var note = await CreateNoteAsync("Tasks", "milk");
        await EnableAsync();
        await PassAsync();
        var written = File.GetLastWriteTimeUtc(SyncedPath("Tasks.md"));

        await SetFunctionsAsync(note.Id, LineFunction.ToDo);
        var report = await PassAsync();

        Assert.Equal(0, report.Written + report.Imported + report.Conflicts);
        Assert.Equal("milk", ReadSynced("Tasks.md"));
        Assert.Equal(written, File.GetLastWriteTimeUtc(SyncedPath("Tasks.md")));
        Assert.Equal([LineFunction.ToDo], Functions("milk", (await GetNoteAsync(note.Id)).LineFunctions));
    }

    [Fact]
    public async Task NoteBeingEdited_DeferredImportKeepsFunctionsUntilItRunsAsync()
    {
        var note = await CreateNoteAsync("Busy", "milk");
        var encoded = await SetFunctionsAsync(note.Id, LineFunction.ToDo);
        await EnableAsync();
        await PassAsync();

        EditFile("Busy.md", "milk\nbread");
        _sync.IsNoteBeingEdited = id => id == note.Id;
        await PassAsync();

        Assert.Equal(encoded, (await GetNoteAsync(note.Id)).LineFunctions);

        _sync.IsNoteBeingEdited = _ => false;
        await PassAsync();

        var row = await GetNoteAsync(note.Id);
        Assert.Equal([LineFunction.ToDo, LineFunction.None], Functions(row.Content, row.LineFunctions));
    }

    private static LineFunction[] Functions(string content, string? encoded)
    {
        var lines = LineFunctionCodec.SplitLines(content);
        return LineFunctionCodec.Decode(encoded, lines, out _) ?? new LineFunction[lines.Length];
    }

    /// <summary>Puts <paramref name="functions"/> on the note's current text and returns them encoded.</summary>
    private async Task<string?> SetFunctionsAsync(Guid id, params LineFunction[] functions)
    {
        _clock.Advance(TimeSpan.FromSeconds(1));
        var row = await GetNoteAsync(id);
        var encoded = LineFunctionCodec.Encode(LineFunctionCodec.SplitLines(row.Content), functions);
        var result = await _notes.SaveContentAsync(id, row.Content, 0, row.UpdatedUtc, encoded, CancellationToken.None);
        Assert.True(result.Applied);
        return encoded;
    }

    private async Task<Note> GetNoteAsync(Guid id) => (await _noteRows.GetAsync(id, CancellationToken.None))!;

    private async Task<Guid> CreateFolderAsync(string name)
    {
        var result = await _folders.CreateAsync(name, CancellationToken.None);
        return result.Folder!.Id;
    }

    private Task InsertFolderRawAsync(Guid id, string name) =>
        _environment.InsertRowsAsync([new NoteFolderEntity { Id = id, Name = name, CreatedUtc = DateTime.UtcNow }], CancellationToken.None);

    private string SyncedPath(string relative) => Path.Combine(_syncRoot, relative);

    private string ReadSynced(string relative) => File.ReadAllText(SyncedPath(relative), _utf8);

    /// <summary>Every file under the sync folder except conflict copies, relative and sorted.</summary>
    private List<string> SyncedFiles() =>
        Directory.EnumerateFiles(_syncRoot, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(_syncRoot, path))
            .Where(path => !path.StartsWith(AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME, StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>Writes the file as another program would, and moves its timestamp so the change cannot hide.</summary>
    private void EditFile(string relative, string content)
    {
        var path = SyncedPath(relative);
        File.WriteAllText(path, content, _utf8);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(2));
    }
}
