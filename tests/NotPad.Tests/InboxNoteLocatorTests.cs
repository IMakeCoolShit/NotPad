using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The quick-capture inbox: made once, remembered, and replaced rather than misused when it goes away.</summary>
public sealed class InboxNoteLocatorTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _rows;
    private readonly AppMetaRepository _appMeta;
    private readonly NoteService _notes;
    private readonly InboxNoteLocator _locator;

    public InboxNoteLocatorTests()
    {
        _rows = new NoteRepository(_environment.ConnectionFactory);
        _appMeta = new AppMetaRepository(_environment.ConnectionFactory);
        _notes = TestNotes.CreateService(_environment);
        _locator = new InboxNoteLocator(_notes, _rows, _appMeta, _environment.Log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _locator.Dispose();
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task GetOrCreate_FirstCall_CreatesTheInboxAndRemembersItAsync()
    {
        var id = await _locator.GetOrCreateAsync(CancellationToken.None);

        var note = await _rows.GetAsync(id, CancellationToken.None);
        Assert.NotNull(note);
        Assert.Equal(AppConstants.INBOX_NOTE_TITLE, note.Title);
        Assert.Equal(id.ToString("D"), await _appMeta.GetAsync(AppConstants.META_KEY_INBOX_NOTE_ID, CancellationToken.None));
        Assert.Equal(id, await _locator.GetOrCreateAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetOrCreate_ConcurrentCalls_CreateOneNoteAsync()
    {
        var ids = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _locator.GetOrCreateAsync(CancellationToken.None)));

        Assert.Single(ids.Distinct());
        Assert.Equal(1, await _notes.CountNotesAsync(AppConstants.INBOX_NOTE_TITLE, CancellationToken.None));
    }

    [Fact]
    public async Task GetOrCreate_StoredInboxDeleted_AdoptsAnExistingUnboundInboxAsync()
    {
        var first = await _locator.GetOrCreateAsync(CancellationToken.None);
        var other = await _notes.CreateWithContentAsync(AppConstants.INBOX_NOTE_TITLE, "kept", openTab: false, CancellationToken.None);
        await _notes.DeleteAsync(first, CancellationToken.None);
        _locator.Forget();

        Assert.Equal(other.Id, await _locator.GetOrCreateAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetOrCreate_StoredInboxDeletedAndNoOther_CreatesANewOneAsync()
    {
        var first = await _locator.GetOrCreateAsync(CancellationToken.None);
        await _notes.DeleteAsync(first, CancellationToken.None);

        // Not even Forget: the cached id is checked against the store on every call.
        var second = await _locator.GetOrCreateAsync(CancellationToken.None);

        Assert.NotEqual(first, second);
        Assert.NotNull(await _rows.GetAsync(second, CancellationToken.None));
    }

    [Fact]
    public async Task GetOrCreate_StoredInboxBoundToAFile_IsReplacedNotUsedAsync()
    {
        var path = _environment.CreateScratchFile("inbox.txt", "on disk"u8);
        var linked = await _notes.CreateFromFileAsync(path, CancellationToken.None);
        await _appMeta.SetAsync(AppConstants.META_KEY_INBOX_NOTE_ID, linked.Id.ToString("D"), CancellationToken.None);

        var id = await _locator.GetOrCreateAsync(CancellationToken.None);

        Assert.NotEqual(linked.Id, id);
        var note = await _rows.GetAsync(id, CancellationToken.None);
        Assert.NotNull(note);
        Assert.Null(note.LinkedFilePath);
    }
}
