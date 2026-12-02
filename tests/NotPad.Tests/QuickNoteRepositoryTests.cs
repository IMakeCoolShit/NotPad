using System.Globalization;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The quick notes table and the text that a batch of them becomes.</summary>
public sealed class QuickNoteRepositoryTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly QuickNoteRepository _quickNotes;

    public QuickNoteRepositoryTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _quickNotes = new QuickNoteRepository(_environment.ConnectionFactory);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    private async Task<Guid> NewNoteAsync()
    {
        Note note = new() { Title = "n", Content = string.Empty, CreatedUtc = DateTime.UtcNow, UpdatedUtc = DateTime.UtcNow };
        await _notes.InsertAsync(note, CancellationToken.None);
        return note.Id;
    }

    [Fact]
    public async Task Insert_ThenList_ComesBackOldestFirstAsync()
    {
        var noteId = await NewNoteAsync();
        var now = DateTime.UtcNow;
        await _quickNotes.InsertAsync(new QuickNote { NoteId = noteId, Text = "second", CreatedUtc = now.AddSeconds(1) }, CancellationToken.None);
        await _quickNotes.InsertAsync(new QuickNote { NoteId = noteId, Text = "first", CreatedUtc = now }, CancellationToken.None);

        var listed = await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None);

        Assert.Equal(["first", "second"], listed.Select(quickNote => quickNote.Text));
    }

    [Fact]
    public async Task Delete_RemovesOnlyTheGivenOnesAsync()
    {
        var noteId = await NewNoteAsync();
        QuickNote keep = new() { NoteId = noteId, Text = "keep", CreatedUtc = DateTime.UtcNow };
        QuickNote drop = new() { NoteId = noteId, Text = "drop", CreatedUtc = DateTime.UtcNow };
        await _quickNotes.InsertAsync(keep, CancellationToken.None);
        await _quickNotes.InsertAsync(drop, CancellationToken.None);

        await _quickNotes.DeleteAsync([drop.Id, Guid.NewGuid()], CancellationToken.None);

        var listed = await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None);
        Assert.Equal("keep", Assert.Single(listed).Text);
    }

    [Fact]
    public async Task DeletingTheNote_TakesItsQuickNotesWithItAsync()
    {
        var noteId = await NewNoteAsync();
        await _quickNotes.InsertAsync(new QuickNote { NoteId = noteId, Text = "gone", CreatedUtc = DateTime.UtcNow }, CancellationToken.None);

        await _notes.DeleteAsync(noteId, CancellationToken.None);

        Assert.Empty(await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None));
    }

    [Fact]
    public void BuildInsertText_OnePerParagraphInTheOrderGiven()
    {
        var text = QuickNotesPanelViewModel.BuildInsertText(["  third  ", "first", "", "second"]);

        Assert.Equal("third\n\nfirst\n\nsecond", text);
    }

    [Fact]
    public async Task ListForNote_PinnedFirstThenOrderThenTimeAsync()
    {
        var noteId = await NewNoteAsync();
        var now = DateTime.UtcNow;
        await InsertAsync(noteId, "old", now);
        await InsertAsync(noteId, "new", now.AddSeconds(4));
        await InsertAsync(noteId, "ordered second", now.AddSeconds(1), sortOrder: 2);
        await InsertAsync(noteId, "ordered first", now.AddSeconds(2), sortOrder: 1);
        await InsertAsync(noteId, "pinned", now.AddSeconds(3), isPinned: true);

        var listed = await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None);

        Assert.Equal(["pinned", "ordered first", "ordered second", "old", "new"], listed.Select(quickNote => quickNote.Text));
    }

    [Fact]
    public async Task ListForNote_OverTheCap_KeepsTheNewestAsync()
    {
        var noteId = await NewNoteAsync();
        var start = DateTime.UtcNow;
        await InsertManyAsync(noteId, AppConstants.MAX_QUICK_NOTES_PER_NOTE + 3, start);

        var listed = await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None);

        Assert.Equal(AppConstants.MAX_QUICK_NOTES_PER_NOTE, listed.Count);
        Assert.Equal(AppConstants.MAX_QUICK_NOTES_PER_NOTE + 3, await _quickNotes.CountForNoteAsync(noteId, CancellationToken.None));
        Assert.DoesNotContain(listed, quickNote => quickNote.Text is "0" or "1" or "2");
        Assert.Equal("3", listed[0].Text);
        Assert.Equal((AppConstants.MAX_QUICK_NOTES_PER_NOTE + 2).ToString(CultureInfo.InvariantCulture), listed[^1].Text);
    }

    [Fact]
    public async Task CountAndStamp_ChangeOnInsertDeleteAndEditAsync()
    {
        var noteId = await NewNoteAsync();
        var empty = await _quickNotes.GetStampAsync(noteId, CancellationToken.None);
        var first = await InsertAsync(noteId, "first", DateTime.UtcNow);

        var afterInsert = await _quickNotes.GetStampAsync(noteId, CancellationToken.None);
        await _quickNotes.UpdateTextAsync(first.Id, "first", "edited", DateTime.UtcNow, CancellationToken.None);
        var afterEdit = await _quickNotes.GetStampAsync(noteId, CancellationToken.None);
        await _quickNotes.SetPinnedAsync(first.Id, isPinned: true, CancellationToken.None);
        var afterPin = await _quickNotes.GetStampAsync(noteId, CancellationToken.None);
        await _quickNotes.DeleteAsync([first.Id], CancellationToken.None);
        var afterDelete = await _quickNotes.GetStampAsync(noteId, CancellationToken.None);

        Assert.Equal(new QuickNoteStamp(0, 0, string.Empty, 0, string.Empty), empty);
        Assert.Equal(1, afterInsert.Count);
        Assert.NotEqual(empty, afterInsert);
        Assert.NotEqual(afterInsert, afterEdit);
        Assert.NotEqual(afterEdit, afterPin);
        Assert.Equal(1, afterPin.PinnedCount);
        Assert.Equal(empty, afterDelete);
        Assert.Equal(0, await _quickNotes.CountForNoteAsync(noteId, CancellationToken.None));
    }

    [Fact]
    public async Task Stamp_DeleteNewestThenInsert_ReusingTheRowId_StillChangesAsync()
    {
        var noteId = await NewNoteAsync();
        await InsertAsync(noteId, "old", DateTime.UtcNow.AddMinutes(-5));
        var newest = await InsertAsync(noteId, "newest", DateTime.UtcNow.AddMinutes(-1));
        var before = await _quickNotes.GetStampAsync(noteId, CancellationToken.None);

        // Same count and same total text length as before ("newest" and "latest" are both six characters), so only the
        // newest creation time can tell the two sets of cards apart.
        await _quickNotes.DeleteAsync([newest.Id], CancellationToken.None);
        await InsertAsync(noteId, "latest", DateTime.UtcNow);
        var after = await _quickNotes.GetStampAsync(noteId, CancellationToken.None);

        Assert.Equal(before.Count, after.Count);
        Assert.Equal(before.TextLengthSum, after.TextLengthSum);
        Assert.NotEqual(before, after);
    }

    [Fact]
    public async Task InsertMany_IsAllOrNoneAsync()
    {
        var noteId = await NewNoteAsync();
        QuickNote a = new() { NoteId = noteId, Text = "a", CreatedUtc = DateTime.UtcNow };
        QuickNote b = new() { NoteId = noteId, Text = "b", CreatedUtc = DateTime.UtcNow };
        QuickNote orphan = new() { NoteId = Guid.NewGuid(), Text = "no such note", CreatedUtc = DateTime.UtcNow };

        await Assert.ThrowsAnyAsync<Exception>(() => _quickNotes.InsertManyAsync([a, b, orphan], CancellationToken.None));
        Assert.Equal(0, await _quickNotes.CountForNoteAsync(noteId, CancellationToken.None));

        await _quickNotes.InsertManyAsync([a, b], CancellationToken.None);
        await _quickNotes.InsertManyAsync([a], CancellationToken.None);
        Assert.Equal(2, await _quickNotes.CountForNoteAsync(noteId, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteManyIfUnchanged_KeepsAnEditedCardAsync()
    {
        var noteId = await NewNoteAsync();
        var same = await InsertAsync(noteId, "same", DateTime.UtcNow);
        var edited = await InsertAsync(noteId, "before", DateTime.UtcNow);
        await _quickNotes.UpdateTextAsync(edited.Id, "before", "after", DateTime.UtcNow, CancellationToken.None);

        var deleted = await _quickNotes.DeleteManyIfUnchangedAsync([same, edited], CancellationToken.None);

        Assert.Equal([same.Id], deleted);
        Assert.Equal("after", Assert.Single(await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None)).Text);
    }

    [Fact]
    public async Task SetSortOrders_WritesOnlyTheGivenRowsAsync()
    {
        var noteId = await NewNoteAsync();
        var a = await InsertAsync(noteId, "a", DateTime.UtcNow.AddMinutes(-3), sortOrder: 1);
        var b = await InsertAsync(noteId, "b", DateTime.UtcNow.AddMinutes(-2), sortOrder: 2);
        var c = await InsertAsync(noteId, "c", DateTime.UtcNow.AddMinutes(-1), sortOrder: 3);

        await _quickNotes.SetSortOrdersAsync(
            noteId,
            [new KeyValuePair<Guid, int>(b.Id, 3), new KeyValuePair<Guid, int>(c.Id, 2)],
            CancellationToken.None);

        var listed = await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None);
        Assert.Equal([a.Id, c.Id, b.Id], listed.Select(quickNote => quickNote.Id));
    }

    [Fact]
    public async Task UpdateText_OnlyWhenTheTextIsUnchangedAsync()
    {
        var noteId = await NewNoteAsync();
        var quickNote = await InsertAsync(noteId, "draft", DateTime.UtcNow);
        var editedUtc = DateTime.UtcNow.AddMinutes(1);

        var stale = await _quickNotes.UpdateTextAsync(quickNote.Id, "not what it says", "lost", editedUtc, CancellationToken.None);
        var applied = await _quickNotes.UpdateTextAsync(quickNote.Id, "draft", "final", editedUtc, CancellationToken.None);
        var missing = await _quickNotes.UpdateTextAsync(Guid.NewGuid(), "final", "nowhere", editedUtc, CancellationToken.None);

        Assert.False(stale);
        Assert.True(applied);
        Assert.False(missing);
        var listed = Assert.Single(await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None));
        Assert.Equal("final", listed.Text);
        Assert.Equal(editedUtc, listed.UpdatedUtc);
    }

    [Fact]
    public async Task SetOrder_IsScopedToTheNoteAsync()
    {
        var noteId = await NewNoteAsync();
        var otherNoteId = await NewNoteAsync();
        var now = DateTime.UtcNow;
        var a = await InsertAsync(noteId, "a", now);
        var b = await InsertAsync(noteId, "b", now.AddSeconds(1));
        var foreign = await InsertAsync(otherNoteId, "foreign", now.AddSeconds(2));

        await _quickNotes.SetOrderAsync(noteId, [b.Id, foreign.Id, a.Id], CancellationToken.None);

        var listed = await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None);
        Assert.Equal(["b", "a"], listed.Select(quickNote => quickNote.Text));
        Assert.Equal([1, 3], listed.Select(quickNote => quickNote.SortOrder ?? 0));
        Assert.Null(Assert.Single(await _quickNotes.ListForNoteAsync(otherNoteId, CancellationToken.None)).SortOrder);
    }

    [Fact]
    public async Task Delete_ManyIds_IsOneTransactionAsync()
    {
        var noteId = await NewNoteAsync();
        var now = DateTime.UtcNow;
        var keep = await InsertAsync(noteId, "keep", now);
        var first = await InsertAsync(noteId, "first", now.AddSeconds(1));
        var second = await InsertAsync(noteId, "second", now.AddSeconds(2));

        await _quickNotes.DeleteAsync([first.Id, Guid.NewGuid(), second.Id, Guid.NewGuid()], CancellationToken.None);

        Assert.Equal(keep.Id, Assert.Single(await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None)).Id);
    }

    [Fact]
    public async Task DeleteIfUnchanged_OnlyWhenTheTextMatchesAsync()
    {
        var noteId = await NewNoteAsync();
        var quickNote = await InsertAsync(noteId, "jot", DateTime.UtcNow);

        var refused = await _quickNotes.DeleteIfUnchangedAsync(quickNote.Id, "edited elsewhere", CancellationToken.None);
        var stillThere = await _quickNotes.CountForNoteAsync(noteId, CancellationToken.None);
        var deleted = await _quickNotes.DeleteIfUnchangedAsync(quickNote.Id, "jot", CancellationToken.None);

        Assert.False(refused);
        Assert.Equal(1, stillThere);
        Assert.True(deleted);
        Assert.Equal(0, await _quickNotes.CountForNoteAsync(noteId, CancellationToken.None));
    }

    [Fact]
    public async Task Insert_RoundTripsPinOrderAndEditedTimeAsync()
    {
        var noteId = await NewNoteAsync();
        var createdUtc = DateTime.UtcNow;
        var updatedUtc = createdUtc.AddMinutes(5);
        QuickNote quickNote = new() { NoteId = noteId, Text = "restored", CreatedUtc = createdUtc, IsPinned = true, SortOrder = 7, UpdatedUtc = updatedUtc };

        await _quickNotes.InsertAsync(quickNote, CancellationToken.None);

        var listed = Assert.Single(await _quickNotes.ListForNoteAsync(noteId, CancellationToken.None));
        Assert.Equal(quickNote.Id, listed.Id);
        Assert.True(listed.IsPinned);
        Assert.Equal(7, listed.SortOrder);
        Assert.Equal(createdUtc, listed.CreatedUtc);
        Assert.Equal(updatedUtc, listed.UpdatedUtc);
    }

    private async Task<QuickNote> InsertAsync(Guid noteId, string text, DateTime createdUtc, bool isPinned = false, int? sortOrder = null)
    {
        QuickNote quickNote = new() { NoteId = noteId, Text = text, CreatedUtc = createdUtc, IsPinned = isPinned, SortOrder = sortOrder };
        await _quickNotes.InsertAsync(quickNote, CancellationToken.None);
        return quickNote;
    }

    /// <summary>Inserts <paramref name="count"/> quick notes texted "0", "1"... a second apart, in one transaction for speed.</summary>
    private Task InsertManyAsync(Guid noteId, int count, DateTime start) =>
        _environment.InsertRowsAsync(
            Enumerable.Range(0, count).Select(i => new QuickNoteEntity
            {
                Id = Guid.NewGuid(),
                NoteId = noteId,
                Text = i.ToString(CultureInfo.InvariantCulture),
                CreatedUtc = start.AddSeconds(i)
            }),
            CancellationToken.None);
}
