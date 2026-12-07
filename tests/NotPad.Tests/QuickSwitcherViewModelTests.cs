using Avalonia.Platform.Storage;
using NotPad.Core.Data;
using NotPad.Core.Services;
using NotPad.Core.Storage;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The Ctrl+P switcher: body-text matches, wrap-around selection, opening the chosen note.</summary>
/// <remarks>
/// Enter is pressed straight after the query changes, which is the stale-result bug: the switcher
/// must wait for the in-flight query rather than open whatever the previous letters had found.
/// </remarks>
public sealed class QuickSwitcherViewModelTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _notes;
    private readonly NoteService _service;
    private readonly FakeNoteListCommands _commands = new();
    private readonly QuickSwitcherViewModel _switcher;

    public QuickSwitcherViewModelTests()
    {
        _notes = new NoteRepository(_environment.ConnectionFactory);
        _service = new NoteService(
            _notes,
            new AttachmentRepository(_environment.ConnectionFactory),
            new QuickNoteRepository(_environment.ConnectionFactory),
            new AttachmentFileStore(_environment.Paths, _environment.Log),
            _environment.Paths,
            new LanguageCatalog(),
            _environment.Log,
            new NoteVersionRepository(_environment.ConnectionFactory),
            TimeProvider.System);
        _switcher = new QuickSwitcherViewModel(_service, new LanguageCatalog(), _commands, new FakeDialogs(), _environment.Log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Show_ListsNotesAndSelectsTheFirstAsync()
    {
        await _service.CreateAsync("alpha", cancellationToken: CancellationToken.None);
        await _service.CreateAsync("beta", cancellationToken: CancellationToken.None);

        await _switcher.ShowAsync();

        Assert.True(_switcher.IsOpen);
        Assert.Equal(2, _switcher.Results.Count);
        Assert.Same(_switcher.Results[0], _switcher.SelectedResult);
    }

    [Fact]
    public async Task Query_MatchesBodyText_AndEnterOpensThatNoteAndClosesAsync()
    {
        await _service.CreateAsync("alpha", cancellationToken: CancellationToken.None);
        var target = await _service.CreateAsync("meeting", cancellationToken: CancellationToken.None);
        await _notes.UpdateContentAsync(target.Id, "the vault password rotates", LineFunctionsWrite.Keep, 0, "the vault password rotates", default, DateTime.UtcNow, NoteSnapshotRequest.None, CancellationToken.None);

        await _switcher.ShowAsync();
        _switcher.Query = "VAULT";

        await _switcher.OpenSelectedCommand.ExecuteAsync(null);

        Assert.Equal([target.Id], _commands.Opened);
        Assert.False(_switcher.IsOpen);
        Assert.Empty(_switcher.Results);
    }

    [Fact]
    public async Task OpenSelected_OpensTheNoteBeforeClosingTheSwitcherAsync()
    {
        await _service.CreateAsync("alpha", cancellationToken: CancellationToken.None);
        var openWhileOpening = false;
        _commands.OnOpen = _ => openWhileOpening = _switcher.IsOpen;

        await _switcher.ShowAsync();
        await _switcher.OpenSelectedCommand.ExecuteAsync(null);

        Assert.True(openWhileOpening, "closing first hands focus back to the previous note, where type-ahead lands");
        Assert.False(_switcher.IsOpen);
    }

    [Fact]
    public async Task OpenSelected_EnterDuringTheDebounceThenMoreTyping_OpensTheQueryAsTypedAtEnterAsync()
    {
        var bravo = await _service.CreateAsync("bravo", cancellationToken: CancellationToken.None);
        await _service.CreateAsync("alpha", cancellationToken: CancellationToken.None);

        await _switcher.ShowAsync();
        _switcher.Query = "bra";

        var opening = _switcher.OpenSelectedCommand.ExecuteAsync(null);
        _switcher.Query = "brax";
        await opening;

        Assert.Equal([bravo.Id], _commands.Opened);
    }

    [Fact]
    public async Task OpenSelected_NoMatchAndMoreTyping_SearchesTheNewTextAfterwardsAsync()
    {
        await _service.CreateAsync("alpha", cancellationToken: CancellationToken.None);
        await _switcher.ShowAsync();
        _switcher.Query = "nothing matches this";

        var opening = _switcher.OpenSelectedCommand.ExecuteAsync(null);
        _switcher.Query = "alpha";
        await opening;

        Assert.Empty(_commands.Opened);
        Assert.True(_switcher.IsOpen);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_switcher.Results.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal("alpha", Assert.Single(_switcher.Results).Title);
    }

    [Fact]
    public async Task MoveSelection_WrapsAtBothEndsAsync()
    {
        await _service.CreateAsync("one", cancellationToken: CancellationToken.None);
        await _service.CreateAsync("two", cancellationToken: CancellationToken.None);
        await _switcher.ShowAsync();

        _switcher.MoveSelection(-1);
        Assert.Same(_switcher.Results[^1], _switcher.SelectedResult);

        _switcher.MoveSelection(1);
        Assert.Same(_switcher.Results[0], _switcher.SelectedResult);
    }

    private sealed class FakeNoteListCommands : INoteListCommands
    {
        public List<Guid> Opened { get; } = [];

        public Action<Guid>? OnOpen { get; set; }

        public Task OpenNoteAsync(Guid noteId)
        {
            OnOpen?.Invoke(noteId);
            Opened.Add(noteId);
            return Task.CompletedTask;
        }

        public Task RenameNoteAsync(Guid noteId) => Task.CompletedTask;

        public Task DeleteNoteAsync(Guid noteId) => Task.CompletedTask;
    }

    private sealed class FakeDialogs : IDialogService
    {
        public IDialogService OwnedBy(object viewModel) => this;

        public Task<bool> ConfirmAsync(string title, string message, string confirmText = DialogButtons.OK, string cancelText = DialogButtons.CANCEL, bool destructive = false) =>
            Task.FromResult(false);

        // Throws so a guarded failure inside the switcher fails the test instead of passing silently.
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
