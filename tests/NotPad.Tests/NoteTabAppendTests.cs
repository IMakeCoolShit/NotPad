using NotPad.Core.Data;
using NotPad.Core.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>An open tab's append reports exactly what it inserted, and takes it back out only while the end still matches.</summary>
/// <remarks>Tabs own <c>DispatcherTimer</c>s, so every test runs on the headless UI thread.</remarks>
public sealed class NoteTabAppendTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _rows;
    private readonly NoteService _notes;

    public NoteTabAppendTests()
    {
        _rows = new NoteRepository(_environment.ConnectionFactory);
        _notes = TestNotes.CreateService(_environment);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public Task AppendText_ReturnsExactlyWhatWasInsertedAsync() => RunOnUiAsync(
        async () =>
        {
            using var empty = await OpenTabAsync(string.Empty);
            using var unterminated = await OpenTabAsync("head");
            using var terminated = await OpenTabAsync("head\n");

            var intoEmpty = empty.AppendText("jot\r\n");
            var afterText = unterminated.AppendText("two\nlines");
            var afterBreak = terminated.AppendText("jot");

            Assert.Equal("jot\n", intoEmpty);
            Assert.Equal("jot\n", empty.GetContentForSave());
            Assert.Equal("\ntwo\nlines\n", afterText);
            Assert.Equal("head" + afterText, unterminated.GetContentForSave());
            Assert.Equal("jot\n", afterBreak);
            Assert.Equal("head\n" + afterBreak, terminated.GetContentForSave());
        });

    [Fact]
    public Task TryRemoveAppended_ExactTail_RemovesAsOneUndoStepAsync() => RunOnUiAsync(
        async () =>
        {
            using var tab = await OpenTabAsync("head");
            var appended = tab.AppendText("two\nlines");

            var removed = tab.TryRemoveAppended(appended);

            Assert.True(removed);
            Assert.Equal("head", tab.GetContentForSave());
            Assert.InRange(tab.CaretOffset, 0, "head".Length);
            tab.EditorDocument.Undo();
            Assert.Equal("head\ntwo\nlines\n", tab.GetContentForSave());
        });

    [Fact]
    public Task TryRemoveAppended_ChangedTail_ReturnsFalseAndKeepsTheTextAsync() => RunOnUiAsync(
        async () =>
        {
            using var tab = await OpenTabAsync("head");
            var appended = tab.AppendText("jot");
            tab.AppendText("typed after");

            var removed = tab.TryRemoveAppended(appended);
            var removedNothing = tab.TryRemoveAppended(string.Empty);

            Assert.False(removed);
            Assert.False(removedNothing);
            Assert.Equal("head\njot\ntyped after\n", tab.GetContentForSave());
        });

    private async Task<NoteTabViewModel> OpenTabAsync(string content)
    {
        var note = await _notes.CreateWithContentAsync(null, content, openTab: true, CancellationToken.None);
        var stored = await _rows.GetAsync(note.Id, CancellationToken.None);
        Assert.NotNull(stored);
        return new NoteTabViewModel(stored, _notes, _rows, new LanguageCatalog(), new ScriptedDialogs(), _environment.Log);
    }

    private static Task RunOnUiAsync(Func<Task> body) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                await body();
                return true;
            },
            CancellationToken.None);
}
