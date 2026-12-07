using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.Core.Data;
using NotPad.Core.Services;
using NotPad.Services;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The real history window, off-screen: it shows the versions and the diff, and Escape closes it.</summary>
public sealed class HistoryWindowHeadlessTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly NoteRepository _rows;
    private readonly NoteService _notes;

    public HistoryWindowHeadlessTests()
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
    public Task Window_ShowsVersionsAndDiffRowsAsync() => RunOnUiAsync(async () =>
    {
        var (window, history) = await OpenWindowAsync();
        try
        {
            Assert.Equal("Version history - Plan", window.Title);
            var versions = window.FindControl<ListBox>("VersionList");
            var diff = window.FindControl<ListBox>("DiffList");
            Assert.NotNull(versions);
            Assert.NotNull(diff);
            await HeadlessShell.SettleUntilAsync(() => diff.GetRealizedContainers().Any());

            Assert.Equal(1, versions.ItemCount);
            Assert.Same(history.SelectedVersion, versions.SelectedItem);
            Assert.Contains(history.DiffLines, line => line.IsRemoved && line.Text == "b");
            Assert.Contains(history.DiffLines, line => line.IsAdded && line.Text == "B");
            Assert.Equal(history.DiffLines.Count, diff.ItemCount);
            Assert.Contains(
                diff.GetRealizedContainers().OfType<ListBoxItem>(),
                item => item.GetVisualDescendants().OfType<Grid>().Any(grid => grid.Classes.Contains("diffAdded")));
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task Escape_ClosesAsync() => RunOnUiAsync(async () =>
    {
        var (window, _) = await OpenWindowAsync();
        var closed = false;
        window.Closed += (_, _) => closed = true;

        // Press only: the window is gone by the time a release would be delivered.
        window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);

        await HeadlessShell.SettleUntilAsync(() => closed);
        Assert.Null(window.DataContext);
    });

    private async Task<(HistoryWindow Window, HistoryViewModel History)> OpenWindowAsync()
    {
        var note = await _notes.CreateWithContentAsync("Plan", "a\nb\nc", openTab: false, CancellationToken.None);
        await _notes.SaveContentAsync(note.Id, "a\nB\nc", 0, note.UpdatedUtc, CancellationToken.None);

        HistoryViewModel history = new(
            note.Id, note.Title, _notes, _rows, new NoOpenTabs(), new NoClipboard(), _ => { }, new ThrowingDialogs(), _environment.Log);
        HistoryWindow window = new() { DataContext = history };
        window.Show();
        await history.LoadAsync(CancellationToken.None);
        await (history.PendingDiff ?? Task.CompletedTask);
        Dispatcher.UIThread.RunJobs();
        return (window, history);
    }

    private static Task RunOnUiAsync(Func<Task> body) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                await body();
                return true;
            },
            CancellationToken.None);

    private sealed class NoOpenTabs : INoteWriter
    {
        public Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("History never appends.");

        public Task<JotUndoOutcome> RemoveAppendedAsync(Guid noteId, string appended, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("History never appends.");

        public NoteTabViewModel? FindOpenTab(Guid noteId) => null;
    }

    private sealed class NoClipboard : IClipboardService
    {
        public bool IsAvailable => false;

        public Task<string?> TryGetTextAsync() => Task.FromResult<string?>(null);

        public Task<byte[]?> TryGetImagePngAsync() => Task.FromResult<byte[]?>(null);

        public Task<IReadOnlyList<string>> TryGetFilePathsAsync() => Task.FromResult<IReadOnlyList<string>>([]);

        public Task SetTextAsync(string text) => Task.CompletedTask;

        public Task<bool> SetImageAsync(ReadOnlyMemory<byte> png) => Task.FromResult(false);

        public Task<bool> SetFilesAsync(IReadOnlyList<string> paths) => Task.FromResult(false);
    }

    private sealed class ThrowingDialogs : IDialogService
    {
        public IDialogService OwnedBy(object viewModel) => this;

        public Task<bool> ConfirmAsync(string title, string message, string confirmText = DialogButtons.OK, string cancelText = DialogButtons.CANCEL, bool destructive = false) =>
            Task.FromResult(false);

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
