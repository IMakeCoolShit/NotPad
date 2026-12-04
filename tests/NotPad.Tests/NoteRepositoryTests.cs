using Microsoft.EntityFrameworkCore;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;
using NotPad.Core.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers CRUD, the bounded list, search escaping and tab ordering.</summary>
/// <remarks>
/// <para>
/// Two bugs are worth naming. The first is a search box that treats a user's <c>%</c> as a
/// wildcard, so typing <c>100%</c> matches every note — quietly wrong, and impossible to notice
/// unless someone types a percent sign. The second is an unbounded list: the note panel is the
/// one table that grows on its own, and a query without a LIMIT would load every note body in
/// the database into memory to render six rows of titles.
/// </para>
/// <para>
/// The split-update tests pin the reason there are two update statements: autosave writes only
/// the body, so a rename that lands between two keystrokes must survive.
/// </para>
/// </remarks>
public sealed class NoteRepositoryTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _repository;

    public NoteRepositoryTests()
    {
        _repository = new NoteRepository(_environment.ConnectionFactory);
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
        var note = CreateNote("Bug 123");
        note.Content = "steps to reproduce";
        note.LanguageId = "python";
        note.LinkedFilePath = "/tmp/repro.py";
        note.EncodingName = "utf-16";
        note.WordWrap = true;
        note.IsOpen = false;
        note.TabOrder = 7;
        note.CaretOffset = 42;

        await _repository.InsertAsync(note, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(note.Title, loaded.Title);
        Assert.Equal(note.Content, loaded.Content);
        Assert.Equal(note.LanguageId, loaded.LanguageId);
        Assert.Equal(note.LinkedFilePath, loaded.LinkedFilePath);
        Assert.Equal(note.EncodingName, loaded.EncodingName);
        Assert.True(loaded.WordWrap);
        Assert.False(loaded.IsOpen);
        Assert.Equal(7, loaded.TabOrder);
        Assert.Equal(42, loaded.CaretOffset);
        Assert.Equal(note.CreatedUtc, loaded.CreatedUtc, TimeSpan.FromMilliseconds(1));
        Assert.Equal(DateTimeKind.Utc, loaded.UpdatedUtc.Kind);
    }

    [Fact]
    public async Task GetAsync_UnknownId_ReturnsNullAsync()
    {
        Assert.Null(await _repository.GetAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task InsertAsync_NullLinkedFilePath_StoresSqlNullAsync()
    {
        var note = CreateNote("no file");
        note.LinkedFilePath = null;

        await _repository.InsertAsync(note, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Null(loaded.LinkedFilePath);
    }

    [Fact]
    public async Task UpdateContentAsync_LeavesTitleAndLanguageAloneAsync()
    {
        var note = CreateNote("original title");
        note.LanguageId = "csharp";
        await _repository.InsertAsync(note, CancellationToken.None);

        var stored = await _repository.UpdateContentAsync(
            note.Id, "new body", LineFunctionsWrite.Keep, 9, NoteTitle.FromContent("new body"), expectedUpdatedUtc: default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal("original title", stored);
        Assert.NotNull(loaded);
        Assert.Equal("new body", loaded.Content);
        Assert.Equal(9, loaded.CaretOffset);
        Assert.Equal("original title", loaded.Title);
        Assert.Equal("csharp", loaded.LanguageId);
    }

    [Fact]
    public async Task UpdateContentAsync_StaleExpectedTimestamp_WritesNothingAndSaysSoAsync()
    {
        var note = CreateNote("contested");
        note.Content = "the winner's paragraph";
        await _repository.InsertAsync(note, CancellationToken.None);

        // What a second instance holds: the timestamp the row had when it loaded the note, before
        // this process wrote to it.
        var staleExpectation = note.UpdatedUtc.AddMinutes(-5);

        var stored = await _repository.UpdateContentAsync(
            note.Id, "the loser's paragraph", LineFunctionsWrite.Keep, 0, "the loser's paragraph", staleExpectation, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.Null(stored);
        Assert.NotNull(loaded);
        Assert.Equal("the winner's paragraph", loaded.Content);
    }

    [Fact]
    public async Task UpdateContentAsync_MatchingExpectedTimestamp_WritesAsync()
    {
        var note = CreateNote("uncontested");
        await _repository.InsertAsync(note, CancellationToken.None);

        var loadedBefore = await _repository.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loadedBefore);

        var stored = await _repository.UpdateContentAsync(
            note.Id, "mine", LineFunctionsWrite.Keep, 0, "mine", loadedBefore.UpdatedUtc, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        Assert.NotNull(stored);
    }

    [Fact]
    public async Task UpdateContentAsync_AutomaticTitle_StoresAndReturnsTheDerivedTitleAsync()
    {
        var note = CreateNote(AppConstants.UNTITLED_NOTE_TITLE);
        note.TitleIsAuto = true;
        await _repository.InsertAsync(note, CancellationToken.None);

        var stored = await _repository.UpdateContentAsync(
            note.Id, "Groceries\nmilk", LineFunctionsWrite.Keep, 0, "Groceries", expectedUpdatedUtc: default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal("Groceries", stored);
        Assert.NotNull(loaded);
        Assert.Equal("Groceries", loaded.Title);
        Assert.True(loaded.TitleIsAuto);
    }

    [Fact]
    public async Task UpdateContentAsync_LinkedNote_KeepsItsTitleEvenWhenFlaggedAutomaticAsync()
    {
        var note = CreateNote("a.txt");
        note.TitleIsAuto = true;
        note.LinkedFilePath = "/tmp/a.txt";
        await _repository.InsertAsync(note, CancellationToken.None);

        var stored = await _repository.UpdateContentAsync(
            note.Id, "Something else", LineFunctionsWrite.Keep, 0, "Something else", expectedUpdatedUtc: default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        Assert.Equal("a.txt", stored);
    }

    [Fact]
    public async Task SetTitleAsync_StaleExpectation_WritesAndReportsANewerRowAsync()
    {
        var note = CreateNote("before");
        await _repository.InsertAsync(note, CancellationToken.None);

        var outcome = await _repository.SetTitleAsync(
            note.Id, "after", isAutomatic: false, note.UpdatedUtc.AddMinutes(-5), DateTime.UtcNow, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal(TitleWriteOutcome.WrittenOverNewerRow, outcome);
        Assert.NotNull(loaded);
        Assert.Equal("after", loaded.Title);
    }

    [Fact]
    public async Task SetTitleAsync_MatchingExpectation_ReportsWrittenAsync()
    {
        var note = CreateNote("before");
        await _repository.InsertAsync(note, CancellationToken.None);
        var loadedBefore = await _repository.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loadedBefore);

        var outcome = await _repository.SetTitleAsync(
            note.Id, "after", isAutomatic: false, loadedBefore.UpdatedUtc, DateTime.UtcNow, CancellationToken.None);

        Assert.Equal(TitleWriteOutcome.Written, outcome);
    }

    [Fact]
    public async Task SetTitleAsync_UnknownId_ReportsNoteMissingAsync()
    {
        Assert.Equal(
            TitleWriteOutcome.NoteMissing,
            await _repository.SetTitleAsync(Guid.NewGuid(), "nobody", isAutomatic: false, expectedUpdatedUtc: default, DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(
            TitleWriteOutcome.NoteMissing,
            await _repository.SetTitleAsync(Guid.NewGuid(), "nobody", isAutomatic: false, DateTime.UtcNow, DateTime.UtcNow, CancellationToken.None));
    }

    [Fact]
    public async Task SetTitleAsync_ManualTitle_StopsAutosaveDerivingAsync()
    {
        var note = CreateNote(AppConstants.UNTITLED_NOTE_TITLE);
        note.TitleIsAuto = true;
        await _repository.InsertAsync(note, CancellationToken.None);

        await _repository.SetTitleAsync(note.Id, "Sprint plan", isAutomatic: false, expectedUpdatedUtc: default, DateTime.UtcNow, CancellationToken.None);
        var stored = await _repository.UpdateContentAsync(
            note.Id, "Goals for Q4", LineFunctionsWrite.Keep, 0, "Goals for Q4", expectedUpdatedUtc: default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal("Sprint plan", stored);
        Assert.NotNull(loaded);
        Assert.False(loaded.TitleIsAuto);
    }

    [Fact]
    public async Task GetTitleSourceAsync_LongLinkedBody_ReturnsOnlyTheStartAndTheFileAsync()
    {
        var note = CreateNote("long");
        note.Content = "First line\n" + new string('x', 10_000);
        note.LinkedFilePath = "/tmp/long.txt";
        await _repository.InsertAsync(note, CancellationToken.None);

        var source = await _repository.GetTitleSourceAsync(note.Id, 16, CancellationToken.None);

        Assert.NotNull(source);
        Assert.Equal(note.Content[..16], source.Value.ContentStart);
        Assert.Equal("/tmp/long.txt", source.Value.LinkedFilePath);
    }

    [Fact]
    public async Task GetTitleSourceAsync_UnknownId_ReturnsNullAsync()
    {
        Assert.Null(await _repository.GetTitleSourceAsync(Guid.NewGuid(), 16, CancellationToken.None));
    }

    [Fact]
    public async Task InsertAsync_TitleIsAuto_RoundTripsAsync()
    {
        var automatic = CreateNote(AppConstants.UNTITLED_NOTE_TITLE);
        automatic.TitleIsAuto = true;
        var manual = CreateNote("named");
        await _repository.InsertAsync(automatic, CancellationToken.None);
        await _repository.InsertAsync(manual, CancellationToken.None);

        var loadedAutomatic = await _repository.GetAsync(automatic.Id, CancellationToken.None);
        var loadedManual = await _repository.GetAsync(manual.Id, CancellationToken.None);

        Assert.NotNull(loadedAutomatic);
        Assert.NotNull(loadedManual);
        Assert.True(loadedAutomatic.TitleIsAuto);
        Assert.False(loadedManual.TitleIsAuto);
    }

    [Fact]
    public async Task SetTitleAsync_LeavesTheBodyAndTheTabStateAloneAsync()
    {
        var note = CreateNote("original title");
        note.Content = "irreplaceable prose";
        note.IsOpen = false;
        note.TabOrder = 7;
        await _repository.InsertAsync(note, CancellationToken.None);

        var outcome = await _repository.SetTitleAsync(
            note.Id, "renamed", isAutomatic: false, expectedUpdatedUtc: default, DateTime.UtcNow, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal(TitleWriteOutcome.Written, outcome);
        Assert.NotNull(loaded);
        Assert.Equal("renamed", loaded.Title);
        Assert.Equal("irreplaceable prose", loaded.Content);
        Assert.False(loaded.IsOpen, "a rename has no business reopening a tab the user closed");
        Assert.Equal(7, loaded.TabOrder);
    }

    [Fact]
    public async Task SetLanguageAsync_UnknownId_AffectsNoRowsAsync()
    {
        Assert.Equal(0, await _repository.SetLanguageAsync(Guid.NewGuid(), "json", DateTime.UtcNow, CancellationToken.None));
    }

    [Fact]
    public async Task GetNextTabOrderAsync_IsOnePastTheHighestOpenTabAsync()
    {
        var first = CreateNote("one");
        first.TabOrder = 0;
        var second = CreateNote("two");
        second.TabOrder = 41;
        var closed = CreateNote("closed");
        closed.IsOpen = false;
        closed.TabOrder = 900;

        await _repository.InsertAsync(first, CancellationToken.None);
        await _repository.InsertAsync(second, CancellationToken.None);
        await _repository.InsertAsync(closed, CancellationToken.None);

        Assert.Equal(42, await _repository.GetNextTabOrderAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetNextTabOrderAsync_NoOpenTabs_IsZeroAsync()
    {
        Assert.Equal(0, await _repository.GetNextTabOrderAsync(CancellationToken.None));
    }

    [Fact]
    public async Task FindByLinkedPathAsync_DifferentCase_MatchesOnlyOnWindowsAsync()
    {
        var note = CreateNote("todo.txt");
        note.LinkedFilePath = Path.Combine(Path.GetTempPath(), "Notes", "Todo.txt");
        await _repository.InsertAsync(note, CancellationToken.None);

        var found = await _repository.FindByLinkedPathAsync(note.LinkedFilePath.ToUpperInvariant(), CancellationToken.None);

        Assert.Equal(OperatingSystem.IsWindows() ? note.Id : null, found?.Id);
    }

    [Fact]
    public async Task FindByLinkedPathAsync_ReturnsTheNoteAlreadyBoundToThatFileAsync()
    {
        var note = CreateNote("crash.log");
        note.LinkedFilePath = Path.Combine(Path.GetTempPath(), "crash.log");
        await _repository.InsertAsync(note, CancellationToken.None);

        var found = await _repository.FindByLinkedPathAsync(note.LinkedFilePath, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(note.Id, found.Id);
        Assert.Null(await _repository.FindByLinkedPathAsync(Path.Combine(Path.GetTempPath(), "other.log"), CancellationToken.None));
    }

    [Fact]
    public async Task ExistsAsync_DistinguishesALiveRowFromADeletedOneAsync()
    {
        var note = CreateNote("here");
        await _repository.InsertAsync(note, CancellationToken.None);

        Assert.True(await _repository.ExistsAsync(note.Id, CancellationToken.None));

        await _repository.DeleteAsync(note.Id, CancellationToken.None);

        Assert.False(await _repository.ExistsAsync(note.Id, CancellationToken.None));
    }

    [Fact]
    public async Task UpdateAfterFileSaveAsync_WritesBothHalvesAndKeepsTheCaretAsync()
    {
        var note = CreateNote("Untitled");
        note.CaretOffset = 123;
        await _repository.InsertAsync(note, CancellationToken.None);

        var affected = await _repository.UpdateAfterFileSaveAsync(
            note.Id, "bug-123.txt", "/tmp/bug-123.txt", "utf-8", "saved body", LineFunctionsWrite.Keep, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.Equal(1, affected);
        Assert.NotNull(loaded);
        Assert.Equal("bug-123.txt", loaded.Title);
        Assert.Equal("/tmp/bug-123.txt", loaded.LinkedFilePath);
        Assert.Equal("saved body", loaded.Content);
        Assert.True(
            loaded.CaretOffset == 123, "saving to a file does not move the caret, so it must not overwrite it");
    }

    [Fact]
    public async Task SetOpenStateAsync_ClosingATab_KeepsTheNoteAsync()
    {
        var note = CreateNote("still here");
        await _repository.InsertAsync(note, CancellationToken.None);

        await _repository.SetOpenStateAsync(note.Id, isOpen: false, tabOrder: 0, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.False(loaded.IsOpen);
        Assert.Equal(1, await _repository.CountAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteAsync_RemovesTheRowAsync()
    {
        var note = CreateNote("doomed");
        await _repository.InsertAsync(note, CancellationToken.None);

        await _repository.DeleteAsync(note.Id, CancellationToken.None);

        Assert.Null(await _repository.GetAsync(note.Id, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteAsync_UnknownId_DoesNotThrowAsync()
    {
        await _repository.DeleteAsync(Guid.NewGuid(), CancellationToken.None);
    }

    [Fact]
    public async Task ListSummariesAsync_OrdersByUpdatedDescendingAsync()
    {
        await InsertWithUpdatedAsync("oldest", DateTime.UtcNow.AddHours(-3));
        await InsertWithUpdatedAsync("newest", DateTime.UtcNow);
        await InsertWithUpdatedAsync("middle", DateTime.UtcNow.AddHours(-1));

        var summaries = await _repository.ListSummariesAsync(null, AppConstants.NOTE_LIST_PAGE_SIZE, 0, CancellationToken.None);

        Assert.Equal(["newest", "middle", "oldest"], summaries.Select(summary => summary.Title));
    }

    [Fact]
    public async Task ListSummariesAsync_RespectsTheLimitAndOffsetAsync()
    {
        for (var index = 0; index < 5; index++)
        {
            await InsertWithUpdatedAsync($"note {index}", DateTime.UtcNow.AddMinutes(-index));
        }

        var firstPage = await _repository.ListSummariesAsync(null, 2, 0, CancellationToken.None);
        var secondPage = await _repository.ListSummariesAsync(null, 2, 2, CancellationToken.None);

        Assert.Equal(2, firstPage.Count);
        Assert.Equal(2, secondPage.Count);
        Assert.Equal(["note 0", "note 1"], firstPage.Select(summary => summary.Title));
        Assert.Equal(["note 2", "note 3"], secondPage.Select(summary => summary.Title));
    }

    [Fact]
    public async Task ListSummariesAsync_LimitAboveThePageSize_IsClampedAsync()
    {
        for (var index = 0; index < 5; index++)
        {
            await InsertWithUpdatedAsync($"note {index}", DateTime.UtcNow.AddMinutes(-index));
        }

        var summaries = await _repository.ListSummariesAsync(null, int.MaxValue, 0, CancellationToken.None);

        Assert.Equal(5, summaries.Count);
    }

    [Theory]
    [InlineData("100%", "100%")]
    [InlineData("my_note", "my_note")]
    [InlineData("back\\slash", "back\\slash")]
    public async Task ListSummariesAsync_SearchTermWithLikeMetacharacters_MatchesLiterallyAsync(string title, string term)
    {
        await InsertWithUpdatedAsync(title, DateTime.UtcNow);
        await InsertWithUpdatedAsync("decoy that must not match", DateTime.UtcNow);

        var summaries = await _repository.ListSummariesAsync(term, AppConstants.NOTE_LIST_PAGE_SIZE, 0, CancellationToken.None);

        Assert.Single(summaries);
        Assert.Equal(title, summaries[0].Title);
    }

    [Fact]
    public async Task ListSummariesAsync_BareWildcardTerm_MatchesNothingRatherThanEverythingAsync()
    {
        await InsertWithUpdatedAsync("alpha", DateTime.UtcNow);
        await InsertWithUpdatedAsync("beta", DateTime.UtcNow);

        var summaries = await _repository.ListSummariesAsync("%", AppConstants.NOTE_LIST_PAGE_SIZE, 0, CancellationToken.None);

        Assert.Empty(summaries);
    }

    [Fact]
    public async Task ListSummariesAsync_CarriesTheAttachmentCountAndLinkedFileFlagAsync()
    {
        var note = CreateNote("with attachments");
        note.LinkedFilePath = "/tmp/thing.txt";
        await _repository.InsertAsync(note, CancellationToken.None);

        AttachmentRepository attachments = new(_environment.ConnectionFactory);
        await attachments.InsertAsync(CreateAttachment(note.Id), CancellationToken.None);
        await attachments.InsertAsync(CreateAttachment(note.Id), CancellationToken.None);

        var summaries = await _repository.ListSummariesAsync(null, AppConstants.NOTE_LIST_PAGE_SIZE, 0, CancellationToken.None);

        Assert.Single(summaries);
        Assert.Equal(2, summaries[0].AttachmentCount);
        Assert.True(summaries[0].HasLinkedFile);
    }

    [Fact]
    public async Task CountAsync_WithAndWithoutASearchTerm_CountsTheSameRowsTheListWouldReturnAsync()
    {
        await InsertWithUpdatedAsync("alpha", DateTime.UtcNow);
        await InsertWithUpdatedAsync("alphabet", DateTime.UtcNow);
        await InsertWithUpdatedAsync("beta", DateTime.UtcNow);

        Assert.Equal(3, await _repository.CountAsync(null, CancellationToken.None));
        Assert.Equal(2, await _repository.CountAsync("alpha", CancellationToken.None));
        Assert.Equal(0, await _repository.CountAsync("gamma", CancellationToken.None));
    }

    [Fact]
    public async Task ListSummariesAsync_TermInBodyOnly_MatchesWithASnippetAroundItAsync()
    {
        var note = CreateNote("meeting");
        note.Content = new string('x', 200) + "\n\nThe   Deploy key rotates on Friday.\n" + new string('y', 200);
        await _repository.InsertAsync(note, CancellationToken.None);
        await InsertWithUpdatedAsync("unrelated", DateTime.UtcNow);

        var summaries = await _repository.ListSummariesAsync("deploy KEY", AppConstants.NOTE_LIST_PAGE_SIZE, 0, CancellationToken.None);

        var match = Assert.Single(summaries);
        Assert.NotNull(match.Snippet);
        Assert.Contains("The Deploy key rotates", match.Snippet);
        Assert.StartsWith("…", match.Snippet);
        Assert.EndsWith("…", match.Snippet);
        Assert.Equal(1, await _repository.CountAsync("deploy key", CancellationToken.None));
    }

    [Fact]
    public async Task ListSummariesAsync_NonAsciiTerm_SnippetIsAroundTheMatchNotTheTopAsync()
    {
        var note = CreateNote("trip");
        note.Content = new string('x', 300) + " Москва day two";
        await _repository.InsertAsync(note, CancellationToken.None);

        var summaries = await _repository.ListSummariesAsync("Москва", AppConstants.NOTE_LIST_PAGE_SIZE, 0, CancellationToken.None);

        var match = Assert.Single(summaries);
        Assert.NotNull(match.Snippet);
        Assert.Contains("Москва day two", match.Snippet);
    }

    [Fact]
    public async Task ListSummariesAsync_TitleMatch_RanksFirstAndHasNoSnippetAsync()
    {
        var bodyHit = CreateNote("older");
        bodyHit.Content = "mentions widget here";
        bodyHit.UpdatedUtc = DateTime.UtcNow;
        await _repository.InsertAsync(bodyHit, CancellationToken.None);
        await InsertWithUpdatedAsync("Widget plan", DateTime.UtcNow.AddDays(-3));

        var summaries = await _repository.ListSummariesAsync("widget", AppConstants.NOTE_LIST_PAGE_SIZE, 0, CancellationToken.None);

        Assert.Equal(2, summaries.Count);
        Assert.Equal("Widget plan", summaries[0].Title);
        Assert.Null(summaries[0].Snippet);
        Assert.Equal("mentions widget here", summaries[1].Snippet);
    }

    [Fact]
    public async Task ListOpenTabsAsync_ReturnsOnlyOpenNotesInTabOrderAsync()
    {
        var first = CreateNote("second tab");
        first.TabOrder = 1;
        var second = CreateNote("first tab");
        second.TabOrder = 0;
        var closed = CreateNote("closed");
        closed.IsOpen = false;

        await _repository.InsertAsync(first, CancellationToken.None);
        await _repository.InsertAsync(second, CancellationToken.None);
        await _repository.InsertAsync(closed, CancellationToken.None);

        var tabs = await _repository.ListOpenTabsAsync(CancellationToken.None);

        Assert.Equal(["first tab", "second tab"], tabs.Select(note => note.Title));
    }

    [Fact]
    public async Task ListFolders_ReturnsTheNamedNotesWithTheirFolderAsync()
    {
        var folder = await CreateFolderAsync("Work");
        var filed = CreateNote("filed");
        filed.FolderId = folder;
        var unfiled = CreateNote("unfiled");
        var closed = CreateNote("closed and filed");
        closed.FolderId = folder;
        closed.IsOpen = false;
        var notAsked = CreateNote("not asked");
        notAsked.FolderId = folder;
        await _repository.InsertAsync(filed, CancellationToken.None);
        await _repository.InsertAsync(unfiled, CancellationToken.None);
        await _repository.InsertAsync(closed, CancellationToken.None);
        await _repository.InsertAsync(notAsked, CancellationToken.None);
        var gone = Guid.NewGuid();

        var folders = await _repository.ListFoldersAsync([filed.Id, unfiled.Id, closed.Id, gone], CancellationToken.None);

        Assert.Equal(3, folders.Count);
        Assert.Equal(folder, folders[filed.Id]);
        Assert.True(folders.ContainsKey(unfiled.Id));
        Assert.Null(folders[unfiled.Id]);
        Assert.Equal(folder, folders[closed.Id]);
        Assert.False(folders.ContainsKey(notAsked.Id));
        Assert.False(folders.ContainsKey(gone));
    }

    [Fact]
    public async Task ListFolders_NoIds_IsEmptyAsync()
    {
        var folders = await _repository.ListFoldersAsync([], CancellationToken.None);

        Assert.Empty(folders);
    }

    [Fact]
    public async Task ReorderTabsAsync_WritesTheIndexOfEachIdAsTabOrderAsync()
    {
        var first = CreateNote("a");
        var second = CreateNote("b");
        var third = CreateNote("c");

        await _repository.InsertAsync(first, CancellationToken.None);
        await _repository.InsertAsync(second, CancellationToken.None);
        await _repository.InsertAsync(third, CancellationToken.None);

        await _repository.ReorderTabsAsync([third.Id, first.Id, second.Id], CancellationToken.None);

        var tabs = await _repository.ListOpenTabsAsync(CancellationToken.None);

        Assert.Equal(["c", "a", "b"], tabs.Select(note => note.Title));
    }

    [Fact]
    public async Task ReorderTabsAsync_EmptyList_IsANoOpAsync()
    {
        await _repository.ReorderTabsAsync([], CancellationToken.None);
    }

    [Fact]
    public async Task UpdateContentAsync_SnapshotRequested_StoresThePreImageAsync()
    {
        var note = await InsertWithContentAsync("before");

        var stored = await _repository.UpdateContentAsync(
            note.Id, "after", LineFunctionsWrite.Keep, 0, "after", note.UpdatedUtc, DateTime.UtcNow, Snapshot(force: false), CancellationToken.None);

        Assert.NotNull(stored);
        var version = Assert.Single(await ListVersionsAsync(note.Id));
        Assert.Equal(6, version.CharCount);
        Assert.Equal(NoteVersionReason.Autosave, version.Reason);
        Assert.Equal("before", (await new NoteVersionRepository(_environment.ConnectionFactory).GetAsync(version.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task UpdateContentAsync_StaleExpectation_RollsTheSnapshotBackAsync()
    {
        var note = await InsertWithContentAsync("winner");

        var stored = await _repository.UpdateContentAsync(
            note.Id, "loser", LineFunctionsWrite.Keep, 0, "loser", note.UpdatedUtc.AddSeconds(-5), DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);

        Assert.Null(stored);
        Assert.Empty(await ListVersionsAsync(note.Id));
        Assert.Equal("winner", (await _repository.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task UpdateContentAsync_WithinInterval_DoesNotSnapshotAgainAsync()
    {
        var note = await InsertWithContentAsync("one");

        await _repository.UpdateContentAsync(note.Id, "two", LineFunctionsWrite.Keep, 0, "two", default, DateTime.UtcNow, Snapshot(force: false), CancellationToken.None);
        await _repository.UpdateContentAsync(note.Id, "three", LineFunctionsWrite.Keep, 0, "three", default, DateTime.UtcNow, Snapshot(force: false), CancellationToken.None);

        Assert.Single(await ListVersionsAsync(note.Id));
    }

    [Fact]
    public async Task UpdateContentAsync_Forced_SnapshotsEvenWithinIntervalAsync()
    {
        var note = await InsertWithContentAsync("one");

        await _repository.UpdateContentAsync(note.Id, "two", LineFunctionsWrite.Keep, 0, "two", default, DateTime.UtcNow, Snapshot(force: false), CancellationToken.None);
        await _repository.UpdateContentAsync(note.Id, "three", LineFunctionsWrite.Keep, 0, "three", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);

        Assert.Equal(2, (await ListVersionsAsync(note.Id)).Count);
    }

    [Fact]
    public async Task UpdateContentAsync_EmptyOrOversizePreImage_IsNotSnapshottedAsync()
    {
        var empty = await InsertWithContentAsync(string.Empty);
        var large = await InsertWithContentAsync(new string('x', 20));

        await _repository.UpdateContentAsync(empty.Id, "now text", LineFunctionsWrite.Keep, 0, "now text", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);
        await _repository.UpdateContentAsync(
            large.Id, "short", LineFunctionsWrite.Keep, 0, "short", default, DateTime.UtcNow, Snapshot(force: true) with { MaxChars = 10 }, CancellationToken.None);

        Assert.Empty(await ListVersionsAsync(empty.Id));
        Assert.Empty(await ListVersionsAsync(large.Id));
    }

    [Fact]
    public async Task UpdateContentAsync_PreImageEqualToNewestVersion_IsNotDuplicatedAsync()
    {
        var note = await InsertWithContentAsync("same");

        // Restore-style round trip: "same" is kept, replaced, written back, then replaced again.
        await _repository.UpdateContentAsync(note.Id, "other", LineFunctionsWrite.Keep, 0, "other", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);
        await _repository.UpdateContentAsync(note.Id, "same", LineFunctionsWrite.Keep, 0, "same", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);
        await _repository.UpdateContentAsync(note.Id, "third", LineFunctionsWrite.Keep, 0, "third", default, DateTime.UtcNow.AddSeconds(1), Snapshot(force: true), CancellationToken.None);

        Assert.Single(await ListVersionsAsync(note.Id));
    }

    [Fact]
    public async Task UpdateContentAsync_PastTheCap_PrunesToTheNewestKeptAsync()
    {
        var note = await InsertWithContentAsync("v0");
        var start = DateTime.UtcNow;

        for (var i = 1; i <= 6; i++)
        {
            await _repository.UpdateContentAsync(
                note.Id, $"v{i}", LineFunctionsWrite.Keep, 0, $"v{i}", default, start.AddSeconds(i), Snapshot(force: true, start.AddSeconds(i)) with { KeepPerNote = 3 }, CancellationToken.None);
        }

        var versions = await ListVersionsAsync(note.Id);
        Assert.Equal(3, versions.Count);
        Assert.Equal([start.AddSeconds(6), start.AddSeconds(5), start.AddSeconds(4)], versions.Select(v => v.CreatedUtc));
    }

    [Fact]
    public async Task UpdateContentAsync_NullCaret_KeepsTheStoredCaretClampedAsync()
    {
        var note = CreateNote("caret");
        note.Content = "a long body of text";
        note.CaretOffset = 15;
        await _repository.InsertAsync(note, CancellationToken.None);

        await _repository.UpdateContentAsync(note.Id, "short", LineFunctionsWrite.Keep, null, "short", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        Assert.Equal(5, (await _repository.GetAsync(note.Id, CancellationToken.None))?.CaretOffset);
    }

    [Fact]
    public async Task UpdateContentAsync_NullCaret_ClampsInUtf16UnitsAndNeverSplitsASurrogatePairAsync()
    {
        var pastTheEnd = CreateNote("past");
        pastTheEnd.CaretOffset = 3;
        var midPair = CreateNote("mid");
        midPair.CaretOffset = 2;
        await _repository.InsertAsync(pastTheEnd, CancellationToken.None);
        await _repository.InsertAsync(midPair, CancellationToken.None);

        await _repository.UpdateContentAsync(pastTheEnd.Id, "a\U0001F600", LineFunctionsWrite.Keep, null, "a", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);
        await _repository.UpdateContentAsync(midPair.Id, "a\U0001F600b", LineFunctionsWrite.Keep, null, "a", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        Assert.Equal(3, (await _repository.GetAsync(pastTheEnd.Id, CancellationToken.None))?.CaretOffset);
        Assert.Equal(1, (await _repository.GetAsync(midPair.Id, CancellationToken.None))?.CaretOffset);
    }

    [Fact]
    public async Task ListAndCount_TermLongerThanTheLimit_FindNothingEvenAnEmptyNoteAsync()
    {
        await InsertWithContentAsync(string.Empty);
        var tooLong = new string('x', SearchPattern.MAX_SEARCH_TERM_CHARS + 1);

        Assert.Empty(await _repository.ListSummariesAsync(tooLong, 50, 0, CancellationToken.None));
        Assert.Equal(0, await _repository.CountAsync(tooLong, CancellationToken.None));
    }

    [Fact]
    public async Task AppendContentAsync_EmptyNote_TakesTheTextAndDerivesTheTitleAsync()
    {
        var note = CreateNote(AppConstants.UNTITLED_NOTE_TITLE);
        note.TitleIsAuto = true;
        await _repository.InsertAsync(note, CancellationToken.None);

        var outcome = await _repository.AppendContentAsync(note.Id, "milk\n", "milk", DateTime.UtcNow, CancellationToken.None);

        Assert.NotNull(outcome);
        Assert.Equal("milk", outcome.Value.Title);
        Assert.Equal("milk\n", (await _repository.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task AppendContentAsync_BodyOfOnlyLineBreaksAndTabs_DerivesTheTitleAsync()
    {
        var note = CreateNote(AppConstants.UNTITLED_NOTE_TITLE);
        note.TitleIsAuto = true;
        note.Content = "\n\t\r\n\u200B\n";
        await _repository.InsertAsync(note, CancellationToken.None);

        var outcome = await _repository.AppendContentAsync(note.Id, "Buy milk\n", "Buy milk", DateTime.UtcNow, CancellationToken.None);

        Assert.NotNull(outcome);
        Assert.Equal("Buy milk", outcome.Value.Title);
    }

    [Fact]
    public async Task AppendContentAsync_NoTrailingNewline_InsertsOneSeparatorAsync()
    {
        var first = await InsertWithContentAsync("first line");
        var second = await InsertWithContentAsync("ends with break\n");

        await _repository.AppendContentAsync(first.Id, "jot\n", "jot", DateTime.UtcNow, CancellationToken.None);
        await _repository.AppendContentAsync(second.Id, "jot\n", "jot", DateTime.UtcNow, CancellationToken.None);

        Assert.Equal("first line\njot\n", (await _repository.GetAsync(first.Id, CancellationToken.None))?.Content);
        Assert.Equal("ends with break\njot\n", (await _repository.GetAsync(second.Id, CancellationToken.None))?.Content);
        Assert.Equal("first line", (await _repository.GetAsync(first.Id, CancellationToken.None))?.Title);
    }

    [Fact]
    public async Task AppendContentAsync_LinkedNote_IsRefusedAsync()
    {
        var note = CreateNote("a.txt");
        note.Content = "file text";
        note.LinkedFilePath = "/tmp/a.txt";
        await _repository.InsertAsync(note, CancellationToken.None);

        var outcome = await _repository.AppendContentAsync(note.Id, "jot\n", "jot", DateTime.UtcNow, CancellationToken.None);

        Assert.Null(outcome);
        Assert.Equal("file text", (await _repository.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task FindByTitleAsync_IsCaseInsensitiveNewestFirstAsync()
    {
        await InsertWithUpdatedAsync("Inbox", DateTime.UtcNow.AddMinutes(-5));
        await InsertWithUpdatedAsync("INBOX", DateTime.UtcNow);
        await InsertWithUpdatedAsync("Inboxes", DateTime.UtcNow);

        var matches = await _repository.FindByTitleAsync("inbox", AppConstants.MAX_TITLE_MATCHES, CancellationToken.None);

        Assert.Equal(["INBOX", "Inbox"], matches.Select(m => m.Title));
    }

    [Fact]
    public async Task ListByTitlePrefixAsync_ListsTemplatesInTitleOrderAsync()
    {
        await InsertWithUpdatedAsync("Template: Meeting", DateTime.UtcNow);
        await InsertWithUpdatedAsync("Template: Daily", DateTime.UtcNow);
        await InsertWithUpdatedAsync("Templates are great", DateTime.UtcNow);
        await InsertWithUpdatedAsync("100% Template: no", DateTime.UtcNow);

        var templates = await _repository.ListByTitlePrefixAsync(AppConstants.TEMPLATE_TITLE_PREFIX, AppConstants.MAX_TEMPLATES, CancellationToken.None);

        Assert.Equal(["Template: Daily", "Template: Meeting"], templates.Select(t => t.Title));
    }

    [Fact]
    public async Task ListSummariesAsync_TitleAndBodyMatches_TitleMatchFirstAsync()
    {
        var byTitle = await InsertWithContentAsync("plain");
        await _repository.SetTitleAsync(byTitle.Id, "invoice notes", false, default, DateTime.UtcNow, CancellationToken.None);
        var byBody = await InsertWithContentAsync("the invoice is attached");
        await _repository.SetTitleAsync(byBody.Id, "body", false, default, DateTime.UtcNow, CancellationToken.None);
        await InsertWithContentAsync("unrelated");

        var summaries = await _repository.ListSummariesAsync("invoice", AppConstants.NOTE_LIST_PAGE_SIZE, 0, CancellationToken.None);

        Assert.Equal(2, summaries.Count);
        Assert.Equal(byTitle.Id, summaries[0].Id);
        Assert.Equal(byBody.Id, summaries[1].Id);
        Assert.Null(summaries[0].Snippet);
        Assert.NotNull(summaries[1].Snippet);
        Assert.Equal(2, await _repository.CountAsync("invoice", CancellationToken.None));
    }
    [Fact]
    public async Task GetTitleAsync_ReadsOnlyTheTitleAsync()
    {
        var note = CreateNote("Titled");
        await _repository.InsertAsync(note, CancellationToken.None);

        Assert.Equal("Titled", await _repository.GetTitleAsync(note.Id, CancellationToken.None));
        Assert.Null(await _repository.GetTitleAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task ListSummariesAsync_FolderScope_ReturnsOnlyThatFolderNewestFirstAsync()
    {
        var folder = await CreateFolderAsync("Work");
        var older = await InsertWithUpdatedAsync("older", DateTime.UtcNow.AddMinutes(-2), folder);
        var newer = await InsertWithUpdatedAsync("newer", DateTime.UtcNow.AddMinutes(-1), folder);
        await InsertWithUpdatedAsync("elsewhere", DateTime.UtcNow, folderId: null);

        var page = await _repository.ListSummariesAsync(null, NoteListScope.InFolder(folder), 10, 0, CancellationToken.None);

        Assert.Equal([newer.Id, older.Id], page.Select(s => s.Id));
        Assert.All(page, s => Assert.Equal(folder, s.FolderId));
    }

    [Fact]
    public async Task ListSummariesAsync_UnfiledScope_IncludesNotesWithUnknownFolderIdAsync()
    {
        var folder = await CreateFolderAsync("Work");
        await InsertWithUpdatedAsync("filed", DateTime.UtcNow, folder);
        var unfiled = await InsertWithUpdatedAsync("unfiled", DateTime.UtcNow.AddMinutes(-1), folderId: null);
        var dangling = await InsertWithUpdatedAsync("dangling", DateTime.UtcNow.AddMinutes(-2), folderId: null);
        Guid? unknownFolder = Guid.NewGuid();
        await _environment.ConnectionFactory.ExecuteAsync(
            (context, token) => context.Notes
                .Where(row => row.Id == dangling.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.FolderId, unknownFolder), token),
            CancellationToken.None);

        var page = await _repository.ListSummariesAsync(null, NoteListScope.Unfiled, 10, 0, CancellationToken.None);

        Assert.Equal([unfiled.Id, dangling.Id], page.Select(s => s.Id));
    }

    [Fact]
    public async Task SearchScoped_MatchesOnlyInsideTheFolderAsync()
    {
        var folder = await CreateFolderAsync("Work");
        var inside = await InsertWithUpdatedAsync("budget inside", DateTime.UtcNow, folder);
        await InsertWithUpdatedAsync("budget outside", DateTime.UtcNow, folderId: null);

        var folderHits = await _repository.ListSummariesAsync("budget", NoteListScope.InFolder(folder), 10, 0, CancellationToken.None);
        var unfiledHits = await _repository.ListSummariesAsync("budget", NoteListScope.Unfiled, 10, 0, CancellationToken.None);
        var allHits = await _repository.ListSummariesAsync("budget", NoteListScope.All, 10, 0, CancellationToken.None);

        Assert.Equal(inside.Id, Assert.Single(folderHits).Id);
        Assert.Equal("budget outside", Assert.Single(unfiledHits).Title);
        Assert.Equal(2, allHits.Count);
    }

    [Fact]
    public async Task CountAsync_RespectsScopeAsync()
    {
        var folder = await CreateFolderAsync("Work");
        await InsertWithUpdatedAsync("plan a", DateTime.UtcNow, folder);
        await InsertWithUpdatedAsync("plan b", DateTime.UtcNow, folder);
        await InsertWithUpdatedAsync("other", DateTime.UtcNow, folderId: null);

        Assert.Equal(3, await _repository.CountAsync(null, NoteListScope.All, CancellationToken.None));
        Assert.Equal(2, await _repository.CountAsync(null, NoteListScope.InFolder(folder), CancellationToken.None));
        Assert.Equal(1, await _repository.CountAsync(null, NoteListScope.Unfiled, CancellationToken.None));
        Assert.Equal(2, await _repository.CountAsync("plan", NoteListScope.InFolder(folder), CancellationToken.None));
        Assert.Equal(0, await _repository.CountAsync("plan", NoteListScope.Unfiled, CancellationToken.None));
        Assert.Equal(3, await _repository.CountAsync(null, CancellationToken.None));
    }

    [Fact]
    public async Task SetFolderAsync_DoesNotChangeUpdatedUtcAsync()
    {
        var folder = await CreateFolderAsync("Work");
        var note = await InsertWithUpdatedAsync("n", DateTime.UtcNow.AddMinutes(-5), folderId: null);
        var before = await _repository.GetUpdatedUtcAsync(note.Id, CancellationToken.None);

        Assert.True(await _repository.SetFolderAsync(note.Id, folder, CancellationToken.None));

        Assert.Equal(before, await _repository.GetUpdatedUtcAsync(note.Id, CancellationToken.None));
        Assert.Equal(folder, (await _repository.GetAsync(note.Id, CancellationToken.None))?.FolderId);
        Assert.True(await _repository.SetFolderAsync(note.Id, null, CancellationToken.None));
        Assert.Null((await _repository.GetAsync(note.Id, CancellationToken.None))?.FolderId);
    }

    [Fact]
    public async Task SetFolderAsync_UnknownFolder_ReturnsFalseAndLeavesNoteAsync()
    {
        var folder = await CreateFolderAsync("Work");
        var note = await InsertWithUpdatedAsync("n", DateTime.UtcNow, folder);

        Assert.False(await _repository.SetFolderAsync(note.Id, Guid.NewGuid(), CancellationToken.None));
        Assert.False(await _repository.SetFolderAsync(Guid.NewGuid(), folder, CancellationToken.None));

        Assert.Equal(folder, (await _repository.GetAsync(note.Id, CancellationToken.None))?.FolderId);
    }

    [Fact]
    public async Task SetSpellCheckAsync_PersistsAndBumpsUpdatedUtcAsync()
    {
        var note = await InsertWithUpdatedAsync("n", DateTime.UtcNow.AddMinutes(-5), folderId: null);
        var bumped = DateTime.UtcNow;

        Assert.Equal(1, await _repository.SetSpellCheckAsync(note.Id, false, bumped, CancellationToken.None));

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.False(loaded.SpellCheck);
        Assert.Equal(bumped, loaded.UpdatedUtc);
        Assert.Equal(0, await _repository.SetSpellCheckAsync(Guid.NewGuid(), false, bumped, CancellationToken.None));
    }

    [Fact]
    public async Task GetAsync_MapsFolderIdAndSpellCheckAsync()
    {
        var folder = await CreateFolderAsync("Work");
        var note = CreateNote("mapped");
        note.FolderId = folder;
        note.SpellCheck = false;
        await _repository.InsertAsync(note, CancellationToken.None);
        var plain = await InsertWithUpdatedAsync("plain", DateTime.UtcNow, folderId: null);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);
        var loadedPlain = await _repository.GetAsync(plain.Id, CancellationToken.None);

        Assert.Equal(folder, loaded?.FolderId);
        Assert.False(loaded?.SpellCheck);
        Assert.Null(loadedPlain?.FolderId);
        Assert.True(loadedPlain?.SpellCheck);
    }

    private async Task<Guid> CreateFolderAsync(string name)
    {
        var id = Guid.NewGuid();
        var outcome = await new NoteFolderRepository(_environment.ConnectionFactory).CreateAsync(id, name, DateTime.UtcNow, CancellationToken.None);
        Assert.Equal(FolderWriteOutcome.Applied, outcome);
        return id;
    }

    private async Task<Note> InsertWithUpdatedAsync(string title, DateTime updatedUtc, Guid? folderId)
    {
        var note = CreateNote(title);
        note.UpdatedUtc = updatedUtc;
        note.FolderId = folderId;
        await _repository.InsertAsync(note, CancellationToken.None);
        return note;
    }

    private const string FUNCTIONS = "0:t:-";
    private const string OTHER_FUNCTIONS = "0:d:-";

    [Fact]
    public async Task Insert_ThenGet_RoundTripsLineFunctionsAsync()
    {
        var note = CreateNote("todo list");
        note.LineFunctions = FUNCTIONS;

        await _repository.InsertAsync(note, CancellationToken.None);

        Assert.Equal(FUNCTIONS, (await _repository.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task UpdateContent_Set_WritesLineFunctionsAsync()
    {
        var note = await InsertWithContentAsync("before");

        var stored = await _repository.UpdateContentAsync(
            note.Id, "after", LineFunctionsWrite.Set(FUNCTIONS), 0, "after", note.UpdatedUtc, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        Assert.NotNull(stored);
        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("after", loaded?.Content);
        Assert.Equal(FUNCTIONS, loaded?.LineFunctions);

        await _repository.UpdateContentAsync(
            note.Id, "after", LineFunctionsWrite.Set(null), 0, "after", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);
        Assert.Null((await _repository.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task UpdateContent_Keep_LeavesThemAsync()
    {
        var note = await InsertWithContentAsync("before");
        await _repository.UpdateContentAsync(
            note.Id, "before", LineFunctionsWrite.Set(FUNCTIONS), 0, "before", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        await _repository.UpdateContentAsync(
            note.Id, "after", LineFunctionsWrite.Keep, 0, "after", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("after", loaded?.Content);
        Assert.Equal(FUNCTIONS, loaded?.LineFunctions);
    }

    [Fact]
    public async Task UpdateContent_StaleExpectation_WritesNeitherAsync()
    {
        var note = await InsertWithContentAsync("winner");

        var stored = await _repository.UpdateContentAsync(
            note.Id, "loser", LineFunctionsWrite.Set(FUNCTIONS), 0, "loser", note.UpdatedUtc.AddSeconds(-5), DateTime.UtcNow,
            NoteSnapshotRequest.None, CancellationToken.None);

        Assert.Null(stored);
        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("winner", loaded?.Content);
        Assert.Null(loaded?.LineFunctions);
    }

    [Fact]
    public async Task Snapshot_CopiesLineFunctionsAsync()
    {
        var note = await InsertWithContentAsync("one");
        await _repository.UpdateContentAsync(
            note.Id, "one", LineFunctionsWrite.Set(FUNCTIONS), 0, "one", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        await _repository.UpdateContentAsync(
            note.Id, "two", LineFunctionsWrite.Set(null), 0, "two", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);

        var summary = Assert.Single(await ListVersionsAsync(note.Id));
        var version = await new NoteVersionRepository(_environment.ConnectionFactory).GetAsync(summary.Id, CancellationToken.None);
        Assert.Equal("one", version?.Content);
        Assert.Equal(FUNCTIONS, version?.LineFunctions);
    }

    [Fact]
    public async Task Snapshot_AutosaveFunctionOnlyChange_MakesNoVersionAsync()
    {
        var note = await InsertWithContentAsync("same");

        await _repository.UpdateContentAsync(
            note.Id, "same", LineFunctionsWrite.Set(FUNCTIONS), 0, "same", default, DateTime.UtcNow, Snapshot(force: false), CancellationToken.None);

        Assert.Empty(await ListVersionsAsync(note.Id));
        Assert.Equal(FUNCTIONS, (await _repository.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task Snapshot_ForcedFunctionOnlyChange_KeepsTheReplacedFunctionsAsync()
    {
        var note = await InsertWithContentAsync("same");
        await _repository.UpdateContentAsync(
            note.Id, "same", LineFunctionsWrite.Set(FUNCTIONS), 0, "same", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        await _repository.UpdateContentAsync(
            note.Id, "same", LineFunctionsWrite.Set(OTHER_FUNCTIONS), 0, "same", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);

        var summary = Assert.Single(await ListVersionsAsync(note.Id));
        var version = await new NoteVersionRepository(_environment.ConnectionFactory).GetAsync(summary.Id, CancellationToken.None);
        Assert.Equal("same", version?.Content);
        Assert.Equal(FUNCTIONS, version?.LineFunctions);
        Assert.Equal(OTHER_FUNCTIONS, (await _repository.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);
    }

    [Fact]
    public async Task Snapshot_ForcedKeepWithSameText_MakesNoVersionAsync()
    {
        var note = await InsertWithContentAsync("same");
        await _repository.UpdateContentAsync(
            note.Id, "same", LineFunctionsWrite.Set(FUNCTIONS), 0, "same", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        await _repository.UpdateContentAsync(
            note.Id, "same", LineFunctionsWrite.Keep, 0, "same", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);
        await _repository.UpdateContentAsync(
            note.Id, "same", LineFunctionsWrite.Set(FUNCTIONS), 0, "same", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);

        Assert.Empty(await ListVersionsAsync(note.Id));
    }

    [Fact]
    public async Task UpdateLineFunctions_MatchingTextAndStamp_WritesOnlyFunctionsAsync()
    {
        var note = await InsertWithContentAsync("task");
        var stamp = (await _repository.GetAsync(note.Id, CancellationToken.None))!.UpdatedUtc;
        var later = stamp.AddSeconds(1);

        var applied = await _repository.UpdateLineFunctionsAsync(note.Id, "task", FUNCTIONS, stamp, later, CancellationToken.None);

        Assert.True(applied);
        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("task", loaded?.Content);
        Assert.Equal(FUNCTIONS, loaded?.LineFunctions);
        Assert.Equal(later, loaded?.UpdatedUtc);
        Assert.Empty(await ListVersionsAsync(note.Id));
    }

    [Fact]
    public async Task UpdateLineFunctions_StaleStampOrOtherText_WritesNothingAsync()
    {
        var note = await InsertWithContentAsync("task");
        var stamp = (await _repository.GetAsync(note.Id, CancellationToken.None))!.UpdatedUtc;

        Assert.False(await _repository.UpdateLineFunctionsAsync(note.Id, "task", FUNCTIONS, stamp.AddSeconds(-5), stamp.AddSeconds(1), CancellationToken.None));
        Assert.False(await _repository.UpdateLineFunctionsAsync(note.Id, "other", FUNCTIONS, stamp, stamp.AddSeconds(1), CancellationToken.None));

        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);
        Assert.Null(loaded?.LineFunctions);
        Assert.Equal(stamp, loaded?.UpdatedUtc);
    }

    [Fact]
    public async Task Snapshot_SameTextDifferentFunctions_IsNotDedupedAsync()
    {
        var note = await KeepBaseVersionThenSetAsync(OTHER_FUNCTIONS);

        await _repository.UpdateContentAsync(
            note.Id, "y", LineFunctionsWrite.Keep, 0, "y", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);

        Assert.Equal(2, (await ListVersionsAsync(note.Id)).Count);
    }

    [Fact]
    public async Task Snapshot_SameTextSameFunctions_IsDedupedAsync()
    {
        var note = await KeepBaseVersionThenSetAsync(FUNCTIONS);

        await _repository.UpdateContentAsync(
            note.Id, "y", LineFunctionsWrite.Keep, 0, "y", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);

        Assert.Single(await ListVersionsAsync(note.Id));
    }

    /// <summary>Keeps "base" with <see cref="FUNCTIONS"/> as the newest version, then puts "base" with <paramref name="functions"/> back in the row.</summary>
    private async Task<Note> KeepBaseVersionThenSetAsync(string functions)
    {
        var note = await InsertWithContentAsync("base");
        await _repository.UpdateContentAsync(
            note.Id, "base", LineFunctionsWrite.Set(FUNCTIONS), 0, "base", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);
        await _repository.UpdateContentAsync(
            note.Id, "x", LineFunctionsWrite.Keep, 0, "x", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);
        await _repository.UpdateContentAsync(
            note.Id, "base", LineFunctionsWrite.Set(functions), 0, "base", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);
        return note;
    }

    [Fact]
    public async Task UpdateAfterFileSave_KeepAndSetAsync()
    {
        var note = CreateNote("a.txt");
        note.LineFunctions = FUNCTIONS;
        await _repository.InsertAsync(note, CancellationToken.None);

        await _repository.UpdateAfterFileSaveAsync(
            note.Id, "a.txt", "/tmp/a.txt", "utf-8", "kept", LineFunctionsWrite.Keep, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);
        Assert.Equal(FUNCTIONS, (await _repository.GetAsync(note.Id, CancellationToken.None))?.LineFunctions);

        await _repository.UpdateAfterFileSaveAsync(
            note.Id, "a.txt", "/tmp/a.txt", "utf-8", "set", LineFunctionsWrite.Set(OTHER_FUNCTIONS), DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);
        var loaded = await _repository.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("set", loaded?.Content);
        Assert.Equal(OTHER_FUNCTIONS, loaded?.LineFunctions);
    }

    [Fact]
    public async Task ListOpenTabs_ReadsLineFunctionsAsync()
    {
        var note = CreateNote("open");
        note.LineFunctions = FUNCTIONS;
        await _repository.InsertAsync(note, CancellationToken.None);

        var tab = Assert.Single(await _repository.ListOpenTabsAsync(CancellationToken.None), row => row.Id == note.Id);

        Assert.Equal(FUNCTIONS, tab.LineFunctions);
    }

    [Fact]
    public async Task VersionGet_ReturnsLineFunctionsAsync()
    {
        var note = await InsertWithContentAsync("old");
        await _repository.UpdateContentAsync(
            note.Id, "old", LineFunctionsWrite.Set(FUNCTIONS), 0, "old", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);
        await _repository.UpdateContentAsync(
            note.Id, "new", LineFunctionsWrite.Keep, 0, "new", default, DateTime.UtcNow, Snapshot(force: true), CancellationToken.None);
        // A version row stored with no line functions at all.
        await _environment.InsertRowsAsync(
            [
                new NoteVersionEntity
                {
                    Id = Guid.NewGuid(),
                    NoteId = note.Id,
                    Title = "pre",
                    CharCount = 1,
                    Reason = (int)NoteVersionReason.Autosave,
                    CreatedUtc = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    Content = "p"
                }
            ],
            CancellationToken.None);

        var versions = new NoteVersionRepository(_environment.ConnectionFactory);
        var list = await ListVersionsAsync(note.Id);

        Assert.Equal(2, list.Count);
        Assert.Equal(FUNCTIONS, (await versions.GetAsync(list.Single(v => v.Title != "pre").Id, CancellationToken.None))?.LineFunctions);
        Assert.Null((await versions.GetAsync(list.Single(v => v.Title == "pre").Id, CancellationToken.None))?.LineFunctions);
    }

    private static NoteSnapshotRequest Snapshot(bool force, DateTime? nowUtc = null)
    {
        var now = nowUtc ?? DateTime.UtcNow;
        return new NoteSnapshotRequest(
            Guid.NewGuid(),
            NoteVersionReason.Autosave,
            force,
            now,
            now.AddMinutes(-AppConstants.NOTE_VERSION_INTERVAL_MINUTES),
            AppConstants.MAX_NOTE_VERSION_CHARS,
            AppConstants.MAX_NOTE_VERSIONS_PER_NOTE);
    }

    private Task<IReadOnlyList<NoteVersionSummary>> ListVersionsAsync(Guid noteId) =>
        new NoteVersionRepository(_environment.ConnectionFactory).ListAsync(noteId, AppConstants.MAX_VERSIONS_LISTED, CancellationToken.None);

    private async Task<Note> InsertWithContentAsync(string content)
    {
        var note = CreateNote(content.Length == 0 ? AppConstants.UNTITLED_NOTE_TITLE : content);
        note.Content = content;
        note.TitleIsAuto = true;
        await _repository.InsertAsync(note, CancellationToken.None);
        return note;
    }

    private async Task InsertWithUpdatedAsync(string title, DateTime updatedUtc)
    {
        var note = CreateNote(title);
        note.UpdatedUtc = updatedUtc;
        await _repository.InsertAsync(note, CancellationToken.None);
    }

    private static Note CreateNote(string title) => new()
    {
        Title = title,
        Content = string.Empty,
        CreatedUtc = DateTime.UtcNow,
        UpdatedUtc = DateTime.UtcNow
    };

    private static Attachment CreateAttachment(Guid noteId) => new()
    {
        NoteId = noteId,
        Kind = AttachmentKind.Image,
        DisplayName = "shot",
        FileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.PNG_EXTENSION),
        ContentType = AppConstants.PNG_CONTENT_TYPE,
        ByteSize = 128,
        CreatedUtc = DateTime.UtcNow
    };
}
