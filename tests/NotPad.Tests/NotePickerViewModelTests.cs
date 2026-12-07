using Avalonia.Platform.Storage;
using NotPad.Core.Services;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The quick-note target picker: fixed choices for an empty query, at most eight matches, Enter uses the typed query.</summary>
public sealed class NotePickerViewModelTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteService _notes;
    private readonly NotePickerViewModel _picker;

    public NotePickerViewModelTests()
    {
        _notes = TestNotes.CreateService(_environment);
        _picker = new NotePickerViewModel(_notes, new FakeDialogs(), _environment.Log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task EmptyQuery_ShowsTheFixedItemsAsync()
    {
        await _notes.CreateAsync("alpha", cancellationToken: CancellationToken.None);
        NotePickerItemViewModel inbox = new(NotePickerItemKind.Inbox, noteId: null, "Inbox", detail: null);
        NotePickerItemViewModel current = new(NotePickerItemKind.CurrentNote, noteId: null, "Current note", detail: null);

        await _picker.OpenAsync([inbox, current]);

        Assert.True(_picker.IsOpen);
        Assert.Equal([inbox, current], _picker.Items);
        Assert.Same(inbox, _picker.SelectedItem);

        _picker.MoveSelection(-1);
        Assert.Same(current, _picker.SelectedItem);
    }

    [Fact]
    public async Task Query_ShowsAtMostEightMatchesAsync()
    {
        for (var i = 0; i < 12; i++)
        {
            await _notes.CreateAsync($"project {i}", cancellationToken: CancellationToken.None);
        }

        await _picker.OpenAsync([]);
        _picker.Query = "project";
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_picker.Items.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(NotePickerViewModel.MAX_RESULTS, _picker.Items.Count);
        Assert.All(_picker.Items, item => Assert.Equal(NotePickerItemKind.Note, item.Kind));
    }

    [Fact]
    public async Task EnterDuringTheDebounce_PicksFromTheTypedQueryAsync()
    {
        var bravo = await _notes.CreateAsync("bravo", cancellationToken: CancellationToken.None);
        await _notes.CreateAsync("alpha", cancellationToken: CancellationToken.None);
        NotePickerItemViewModel? picked = null;
        _picker.Picked += (_, item) => picked = item;

        await _picker.OpenAsync([new NotePickerItemViewModel(NotePickerItemKind.Inbox, noteId: null, "Inbox", detail: null)]);
        _picker.Query = "bra";
        var picking = _picker.PickSelectedCommand.ExecuteAsync(null);
        _picker.Query = "brax";
        await picking;

        Assert.NotNull(picked);
        Assert.Equal(bravo.Id, picked.NoteId);
        Assert.False(_picker.IsOpen);
    }

    [Fact]
    public async Task Cancel_RaisesCancelledAndClosesAsync()
    {
        var cancelled = 0;
        _picker.Cancelled += (_, _) => cancelled++;
        await _picker.OpenAsync([new NotePickerItemViewModel(NotePickerItemKind.Inbox, noteId: null, "Inbox", detail: null)]);

        _picker.CancelCommand.Execute(null);
        _picker.CancelCommand.Execute(null);

        Assert.Equal(1, cancelled);
        Assert.False(_picker.IsOpen);
        Assert.Empty(_picker.Items);
        Assert.Null(_picker.SelectedItem);
    }

    private sealed class FakeDialogs : IDialogService
    {
        public IDialogService OwnedBy(object viewModel) => this;

        public Task<bool> ConfirmAsync(string title, string message, string confirmText = DialogButtons.OK, string cancelText = DialogButtons.CANCEL, bool destructive = false) =>
            Task.FromResult(false);

        // Throws so a guarded failure inside the picker fails the test instead of passing silently.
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
