using System.Text;
using Avalonia.Platform.Storage;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The version history over the real store: listing, the diff, and a restore that never loses the current text.</summary>
public sealed class HistoryViewModelTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _rows;
    private readonly NoteService _notes;
    private readonly FakeWriter _writer = new();
    private readonly FakeClipboard _clipboard = new();
    private readonly ConfirmingDialogs _dialogs = new();
    private readonly List<string> _status = [];

    public HistoryViewModelTests()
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
    public async Task LoadAsync_ListsVersionsNewestFirstAndSelectsNewestAsync()
    {
        var note = await _notes.CreateWithContentAsync("Plan", "one", openTab: false, CancellationToken.None);
        var first = await _notes.SaveContentAsync(note.Id, "two", 0, note.UpdatedUtc, CancellationToken.None);
        await _notes.TryRewriteAsync(note.Id, "three", first.UpdatedUtc, NoteVersionReason.BeforeSyncImport, CancellationToken.None);
        using var history = CreateHistory(note);

        await LoadAsync(history);

        Assert.Equal(["Before a sync import", "Before editing"], history.Versions.Select(version => version.ReasonText));
        Assert.Same(history.Versions[0], history.SelectedVersion);
        Assert.True(history.HasVersions);
        Assert.False(history.ShowEmpty);
        Assert.Equal("Version history - Plan", history.WindowTitle);
    }

    [Fact]
    public async Task LoadAsync_NoVersions_ShowsTheEmptyTextAsync()
    {
        var note = await _notes.CreateWithContentAsync("Plan", "one", openTab: false, CancellationToken.None);
        using var history = CreateHistory(note);

        await history.LoadAsync(CancellationToken.None);

        Assert.True(history.ShowEmpty);
        Assert.Null(history.SelectedVersion);
        Assert.False(history.HasSelection);
    }

    [Fact]
    public async Task SelectingVersion_ComputesDiffAgainstCurrentAsync()
    {
        var note = await _notes.CreateWithContentAsync("Plan", "a\nb\nc", openTab: false, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "a\nB\nc", 0, note.UpdatedUtc, CancellationToken.None);
        using var history = CreateHistory(note);

        await LoadAsync(history);

        Assert.False(history.IsTooLarge);
        Assert.False(history.IsLoading);
        var removed = Assert.Single(history.DiffLines, line => line.IsRemoved);
        var added = Assert.Single(history.DiffLines, line => line.IsAdded);
        Assert.Equal("b", removed.Text);
        Assert.Equal("B", added.Text);
        Assert.Equal("2", removed.OldNumberText);
        Assert.Equal("2", added.NewNumberText);
    }

    [Fact]
    public async Task OnlyChanges_CollapsesLongSameRunsAsync()
    {
        var lines = Enumerable.Range(1, 20).Select(number => "line " + number).ToArray();
        var original = string.Join('\n', lines);
        lines[9] = "changed";
        var note = await _notes.CreateWithContentAsync("Plan", original, openTab: false, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, string.Join('\n', lines), 0, note.UpdatedUtc, CancellationToken.None);
        using var history = CreateHistory(note);

        await LoadAsync(history);

        // 9 same lines before the change: a gap of 6 then 3 of context. 10 after: 3 of context then a gap of 7.
        Assert.Equal(10, history.DiffLines.Count);
        Assert.Equal(["… 6 unchanged lines", "… 7 unchanged lines"], history.DiffLines.Where(line => line.IsGap).Select(line => line.Text));
        Assert.Equal("line 7", history.DiffLines[1].Text);

        history.OnlyChanges = false;

        Assert.Equal(21, history.DiffLines.Count);
        Assert.DoesNotContain(history.DiffLines, line => line.IsGap);
    }

    [Fact]
    public void BuildRows_ShortRunsStayWhole()
    {
        List<DiffLine> lines =
        [
            new(DiffKind.Same, 1, 1, "a"),
            new(DiffKind.Removed, 2, null, "b"),
            new(DiffKind.Same, 3, 2, "c"),
        ];

        var rows = HistoryViewModel.BuildRows(lines, onlyChanges: true);

        Assert.Equal(["a", "b", "c"], rows.Select(row => row.Text));
        Assert.Equal("−", rows[1].Marker);
    }

    [Fact]
    public async Task Restore_ClosedNote_RestoresAndKeepsBeforeRestoreVersionAsync()
    {
        var note = await _notes.CreateWithContentAsync("Plan", "original", openTab: false, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "changed", 0, note.UpdatedUtc, CancellationToken.None);
        using var history = CreateHistory(note);
        var closed = 0;
        history.CloseRequested += (_, _) => closed++;
        await LoadAsync(history);

        await history.RestoreCommand.ExecuteAsync(null);

        Assert.Equal("original", (await _rows.GetAsync(note.Id, CancellationToken.None))?.Content);
        var versions = await _notes.ListVersionsAsync(note.Id, CancellationToken.None);
        Assert.Equal(NoteVersionReason.BeforeRestore, versions[0].Reason);
        Assert.Equal("changed", (await _notes.GetVersionAsync(versions[0].Id, CancellationToken.None))?.Content);
        Assert.Equal(1, closed);
        Assert.StartsWith("Restored the version from ", Assert.Single(_status), StringComparison.Ordinal);
        Assert.Equal(1, _dialogs.Confirms);
    }

    [Fact]
    public async Task Restore_Declined_WritesNothingAsync()
    {
        var note = await _notes.CreateWithContentAsync("Plan", "original", openTab: false, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "changed", 0, note.UpdatedUtc, CancellationToken.None);
        using var history = CreateHistory(note);
        await LoadAsync(history);
        _dialogs.Answer = false;

        await history.RestoreCommand.ExecuteAsync(null);

        Assert.Equal("changed", (await _rows.GetAsync(note.Id, CancellationToken.None))?.Content);
        Assert.Empty(_status);
    }

    [Fact]
    public Task Restore_OpenTabWithUnsavedEdits_FlushesFirstAndTabShowsRestoredTextAsync() => RunOnUiAsync(async () =>
    {
        var note = await _notes.CreateWithContentAsync("Plan", "original", openTab: false, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "changed", 0, note.UpdatedUtc, CancellationToken.None);
        using var tab = await OpenTabAsync(note.Id);
        tab.EditorDocument.InsertText(0, "changed".Length, " and typed");
        Assert.True(tab.HasPendingEdits);
        _writer.Tab = tab;
        using var history = CreateHistory(note);
        await LoadAsync(history);
        Assert.Contains(history.DiffLines, line => line.IsAdded && line.Text == "changed and typed");

        await history.RestoreCommand.ExecuteAsync(null);

        Assert.Equal("original", tab.GetContentForSave());
        Assert.False(tab.HasPendingEdits);
        Assert.Equal("original", (await _rows.GetAsync(note.Id, CancellationToken.None))?.Content);
        var versions = await _notes.ListVersionsAsync(note.Id, CancellationToken.None);
        Assert.Equal(NoteVersionReason.BeforeRestore, versions[0].Reason);
        Assert.Equal("changed and typed", (await _notes.GetVersionAsync(versions[0].Id, CancellationToken.None))?.Content);
        AssertNoConflictFiles();
    });

    [Fact]
    public Task Restore_OpenLinkedTab_GoesThroughTheBufferAndStaysUnsavedAgainstTheFileAsync() => RunOnUiAsync(async () =>
    {
        var path = _environment.CreateScratchFile("linked-history.txt", "from the file"u8);
        var note = await _notes.CreateFromFileAsync(path, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "edited in the app", 0, note.UpdatedUtc, CancellationToken.None);
        using var tab = await OpenTabAsync(note.Id);
        Assert.NotNull(tab.LinkedFilePath);
        _writer.Tab = tab;
        using var history = CreateHistory(note);
        await LoadAsync(history);
        Assert.True(history.HasSelection);

        await history.RestoreCommand.ExecuteAsync(null);

        Assert.Equal("from the file", tab.GetContentForSave());
        Assert.True(tab.IsFileDirty);
        Assert.True(tab.HasUnsavedFileChanges);
        Assert.Equal("from the file", (await _rows.GetAsync(note.Id, CancellationToken.None))?.Content);
        // The store-side restore was not used: no pre-restore version, and Undo is the way back.
        Assert.DoesNotContain(
            await _notes.ListVersionsAsync(note.Id, CancellationToken.None),
            version => version.Reason == NoteVersionReason.BeforeRestore);
        AssertNoConflictFiles();
    });

    [Fact]
    public async Task Restore_ClosedLinkedNote_IsRefusedAndWritesNothingAsync()
    {
        var path = _environment.CreateScratchFile("linked-closed.txt", "from the file"u8);
        var note = await _notes.CreateFromFileAsync(path, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "edited in the app", 0, note.UpdatedUtc, CancellationToken.None);
        using var history = CreateHistory(note);
        await LoadAsync(history);

        await history.RestoreCommand.ExecuteAsync(null);

        Assert.Equal([AppConstants.REWRITE_LINKED_FILE_MESSAGE], _status);
        Assert.Equal("edited in the app", (await _rows.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public Task Restore_Stale_ShowsStatusAndDoesNotWriteAsync() => RunOnUiAsync(async () =>
    {
        var note = await _notes.CreateWithContentAsync("Plan", "original", openTab: false, CancellationToken.None);
        var saved = await _notes.SaveContentAsync(note.Id, "changed", 0, note.UpdatedUtc, CancellationToken.None);
        using var tab = await OpenTabAsync(note.Id);
        _writer.Tab = tab;
        using var history = CreateHistory(note);
        await LoadAsync(history);
        // Another writer (a sync import, another copy of the app) lands while the tab still holds the older stamp.
        await _notes.SaveContentAsync(note.Id, "from elsewhere", 0, saved.UpdatedUtc, CancellationToken.None);
        var closed = 0;
        history.CloseRequested += (_, _) => closed++;

        await history.RestoreCommand.ExecuteAsync(null);

        Assert.Equal("from elsewhere", (await _rows.GetAsync(note.Id, CancellationToken.None))?.Content);
        Assert.Equal([HistoryViewModel.STALE_MESSAGE], _status);
        Assert.Equal(0, closed);
        Assert.Equal("from elsewhere", tab.GetContentForSave());
        Assert.DoesNotContain(
            await _notes.ListVersionsAsync(note.Id, CancellationToken.None),
            version => version.Reason == NoteVersionReason.BeforeRestore);
        AssertNoConflictFiles();
    });

    [Fact]
    public async Task Restore_SameText_ReportsNothingToChangeAsync()
    {
        var note = await _notes.CreateWithContentAsync("Plan", "original", openTab: false, CancellationToken.None);
        var saved = await _notes.SaveContentAsync(note.Id, "changed", 0, note.UpdatedUtc, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "original", 0, saved.UpdatedUtc, CancellationToken.None);
        using var history = CreateHistory(note);
        var closed = 0;
        history.CloseRequested += (_, _) => closed++;
        await LoadAsync(history);
        history.SelectedVersion = history.Versions.Single(version => version.SizeText == "8 chars");
        await WaitForDiffAsync(history);

        await history.RestoreCommand.ExecuteAsync(null);

        Assert.Equal([HistoryViewModel.NOTHING_TO_CHANGE_MESSAGE], _status);
        Assert.Equal("That version is the same as the current text.", history.StatusMessage);
        Assert.Equal(0, closed);
    }

    [Fact]
    public async Task TooLarge_SetsFlagAndRestoreStillWorksAsync()
    {
        StringBuilder big = new();
        for (var i = 0; i <= AppConstants.MAX_DIFF_LINES; i++)
        {
            big.Append('l').Append(i).Append('\n');
        }

        var original = big.ToString();
        var note = await _notes.CreateWithContentAsync("Big", original, openTab: false, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "short now", 0, note.UpdatedUtc, CancellationToken.None);
        using var history = CreateHistory(note);
        await LoadAsync(history);

        Assert.True(history.IsTooLarge);
        Assert.Empty(history.DiffLines);
        Assert.True(history.HasSelection);

        await history.RestoreCommand.ExecuteAsync(null);

        Assert.Equal(original, (await _rows.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task CopyVersion_PutsVersionTextOnClipboardAsync()
    {
        var note = await _notes.CreateWithContentAsync("Plan", "original", openTab: false, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "changed", 0, note.UpdatedUtc, CancellationToken.None);
        using var history = CreateHistory(note);
        await LoadAsync(history);

        await history.CopyVersionCommand.ExecuteAsync(null);

        Assert.Equal("original", _clipboard.Text);
        Assert.Equal("changed", (await _rows.GetAsync(note.Id, CancellationToken.None))?.Content);
    }

    [Fact]
    public async Task Restore_SameTextOtherFunctions_RestoresTheFunctionsAsync()
    {
        var note = await _notes.CreateWithContentAsync("Plan", "task", openTab: false, CancellationToken.None);
        var encoded = LineFunctionCodec.Encode(["task"], [LineFunction.ToDo]);
        var marked = await _notes.SaveContentAsync(note.Id, "task", 0, note.UpdatedUtc, encoded, CancellationToken.None);
        var changed = await _notes.SaveContentAsync(note.Id, "changed", 0, marked.UpdatedUtc, null, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "task", 0, changed.UpdatedUtc, null, CancellationToken.None);
        using var history = CreateHistory(note);
        await LoadAsync(history);
        history.SelectedVersion = history.Versions.Single(version => version.SizeText == "4 chars");
        await WaitForDiffAsync(history);

        await history.RestoreCommand.ExecuteAsync(null);

        var row = await _rows.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("task", row?.Content);
        Assert.Equal(encoded, row?.LineFunctions);
        Assert.StartsWith("Restored the version from ", Assert.Single(_status), StringComparison.Ordinal);
    }

    [Fact]
    public Task Restore_OpenLinkedTab_BringsTheFunctionsBackThroughTheBufferAsync() => RunOnUiAsync(async () =>
    {
        var path = _environment.CreateScratchFile("linked-functions.txt", "task"u8);
        var note = await _notes.CreateFromFileAsync(path, CancellationToken.None);
        var encoded = LineFunctionCodec.Encode(["task"], [LineFunction.ToDo]);
        var marked = await _notes.SaveContentAsync(note.Id, "task", 0, note.UpdatedUtc, encoded, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "edited in the app", 0, marked.UpdatedUtc, null, CancellationToken.None);
        using var tab = await OpenTabAsync(note.Id);
        _writer.Tab = tab;
        using var history = CreateHistory(note);
        await LoadAsync(history);

        await history.RestoreCommand.ExecuteAsync(null);

        Assert.Equal("task", tab.GetContentForSave());
        Assert.Equal(LineFunction.ToDo, tab.GetLineFunction(0));
        var row = await _rows.GetAsync(note.Id, CancellationToken.None);
        Assert.Equal("task", row?.Content);
        Assert.Equal(encoded, row?.LineFunctions);
        AssertNoConflictFiles();
    });

    /// <summary>Every reason as its number: the enum is internal, and a public test method cannot take it.</summary>
    public static TheoryData<int> Reasons()
    {
        TheoryData<int> data = [];
        foreach (var reason in Enum.GetValues<NoteVersionReason>())
        {
            data.Add((int)reason);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Reasons))]
    public void ReasonText_MapsEveryEnumValue(int reason)
    {
        var text = HistoryVersionItemViewModel.DescribeReason((NoteVersionReason)reason);

        Assert.NotEqual(HistoryVersionItemViewModel.FALLBACK_REASON, text);
        Assert.False(string.IsNullOrWhiteSpace(text));
    }

    private HistoryViewModel CreateHistory(Note note) =>
        new(note.Id, note.Title, _notes, _rows, _writer, _clipboard, _status.Add, _dialogs, _environment.Log);

    private static async Task LoadAsync(HistoryViewModel history)
    {
        await history.LoadAsync(CancellationToken.None);
        await WaitForDiffAsync(history);
    }

    private static Task WaitForDiffAsync(HistoryViewModel history) => history.PendingDiff ?? Task.CompletedTask;

    private async Task<NoteTabViewModel> OpenTabAsync(Guid noteId)
    {
        var stored = await _rows.GetAsync(noteId, CancellationToken.None);
        Assert.NotNull(stored);
        return new NoteTabViewModel(stored, _notes, _rows, new LanguageCatalog(), _dialogs, _environment.Log);
    }

    private void AssertNoConflictFiles()
    {
        var conflicts = _environment.Paths.ConflictsDirectory;
        Assert.False(Directory.Exists(conflicts) && Directory.EnumerateFiles(conflicts).Any(), "nothing may be parked in conflicts/");
    }

    /// <summary>Tabs need the UI thread for their timers; the body runs there and is awaited whole.</summary>
    private static Task RunOnUiAsync(Func<Task> body) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                await body();
                return true;
            },
            CancellationToken.None);

    private sealed class FakeWriter : INoteWriter
    {
        public NoteTabViewModel? Tab { get; set; }

        public Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("History never appends.");

        public Task<JotUndoOutcome> RemoveAppendedAsync(Guid noteId, string appended, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("History never appends.");

        public NoteTabViewModel? FindOpenTab(Guid noteId) => Tab?.Id == noteId ? Tab : null;
    }

    private sealed class FakeClipboard : IClipboardService
    {
        public string? Text { get; private set; }

        public bool IsAvailable => true;

        public Task<string?> TryGetTextAsync() => Task.FromResult(Text);

        public Task<byte[]?> TryGetImagePngAsync() => Task.FromResult<byte[]?>(null);

        public Task<IReadOnlyList<string>> TryGetFilePathsAsync() => Task.FromResult<IReadOnlyList<string>>([]);

        public Task SetTextAsync(string text)
        {
            Text = text;
            return Task.CompletedTask;
        }

        public Task<bool> SetImageAsync(ReadOnlyMemory<byte> png) => Task.FromResult(false);

        public Task<bool> SetFilesAsync(IReadOnlyList<string> paths) => Task.FromResult(false);
    }

    private sealed class ConfirmingDialogs : IDialogService
    {
        public IDialogService OwnedBy(object viewModel) => this;

        public bool Answer { get; set; } = true;

        public int Confirms { get; private set; }

        public Task<bool> ConfirmAsync(string title, string message, string confirmText = DialogButtons.OK, string cancelText = DialogButtons.CANCEL, bool destructive = false)
        {
            Confirms++;
            return Task.FromResult(Answer);
        }

        // Throws so a guarded failure fails the test instead of passing silently.
        public Task ShowErrorAsync(string title, string message, string? details = null) =>
            throw new InvalidOperationException($"{message}\n{details}");

        public Task<string?> PromptTextAsync(string title, string message, string initialValue) => Task.FromResult<string?>(null);

        public Task<SaveChangesResult> AskSaveChangesAsync(string displayName) => Task.FromResult(SaveChangesResult.Cancel);

        public Task<string?> OpenFolderAsync(string title) => Task.FromResult<string?>(null);

        public Task<IReadOnlyList<string>> OpenFilesAsync(string title, bool allowMultiple, IReadOnlyList<FilePickerFileType> filters) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> SaveFileAsync(string title, string suggestedFileName, string defaultExtension, IReadOnlyList<FilePickerFileType> filters) =>
            Task.FromResult<string?>(null);
    }
}
