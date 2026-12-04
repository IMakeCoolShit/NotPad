using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Sync;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Folder sync's hooks into the shell: which notes are being edited, and how a pass's result is said.</summary>
public sealed class SyncShellTests
{
    [Fact]
    public Task IsNoteBeingEdited_TrueWhileTabDirtyAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var tab = viewModel.SelectedTab;
            Assert.NotNull(tab);
            var id = tab.Id;
            Assert.NotNull(services.Sync.IsNoteBeingEdited);

            // Asked from the pool, as the sync loop asks it.
            Assert.False(await Task.Run(() => services.Sync.IsNoteBeingEdited!(id)));

            ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "typing");
            Assert.True(await Task.Run(() => services.Sync.IsNoteBeingEdited!(id)));

            await tab.FlushAsync(CancellationToken.None);
            Assert.False(await Task.Run(() => services.Sync.IsNoteBeingEdited!(id)));
            Assert.False(await Task.Run(() => services.Sync.IsNoteBeingEdited!(Guid.NewGuid())));

            // A closed tab is no longer being edited, whatever it held.
            ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, "more ");
            await viewModel.CloseTabCommand.ExecuteAsync(null);
            Assert.False(await Task.Run(() => services.Sync.IsNoteBeingEdited!(id)));
        });

    [Fact]
    public Task OpeningAMirroredFile_OpensItsNoteInsteadOfBindingAnotherAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var root = Path.Combine(Path.GetTempPath(), "notpad-sync-shell-" + Guid.NewGuid().ToString("N"));
            try
            {
                var note = await services.Notes.CreateWithContentAsync("Mirrored", "body", openTab: false, CancellationToken.None);
                await services.Sync.ConfigureAsync(new() { Enabled = true, FolderPath = root }, CancellationToken.None);
                await services.Sync.RunPassNowAsync(CancellationToken.None);
                var file = Path.Combine(root, "Mirrored.md");
                Assert.True(File.Exists(file));

                // The fresh empty tab would otherwise take the file over.
                await viewModel.OpenFileIntoSelectedTabAsync(file);

                Assert.Equal(note.Id, viewModel.SelectedTab?.Id);
                Assert.Null(await services.Notes.FindByLinkedPathAsync(file, CancellationToken.None));
            }
            finally
            {
                await services.Sync.ConfigureAsync(new() { Enabled = false }, CancellationToken.None);
                Directory.Delete(root, recursive: true);
            }
        });

    [Fact]
    public Task PassWithConflict_ShowsStickyMessageAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, _) =>
        {
            FakeSync sync = new();
            viewModel.AttachSync(sync);
            Assert.NotNull(sync.IsNoteBeingEdited);

            await Task.Run(() => sync.Raise(Report(conflicts: 2, SyncProblem.None)));
            await HeadlessShell.SettleUntilAsync(() => viewModel.StatusBar.WarningText.Length > 0);
            Assert.Equal(
                $"Sync kept both versions of 2 note(s). Copies are in {AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME}.",
                viewModel.StatusBar.WarningText);

            // Sticky: it outlives the transient message's few seconds.
            await HeadlessShell.PumpAsync(200);
            Assert.StartsWith("Sync kept both versions", viewModel.StatusBar.WarningText, StringComparison.Ordinal);

            // A missing folder is said once per session.
            viewModel.StatusBar.ClearMessage();
            await Task.Run(() => sync.Raise(Report(conflicts: 0, SyncProblem.FolderMissing)));
            await HeadlessShell.SettleUntilAsync(() => viewModel.StatusBar.WarningText.Length > 0);
            Assert.Equal("Sync folder not found. Sync is paused until it is back.", viewModel.StatusBar.WarningText);

            viewModel.StatusBar.ClearMessage();
            await Task.Run(() => sync.Raise(Report(conflicts: 0, SyncProblem.FolderMissing)));
            await HeadlessShell.PumpAsync(200);
            Assert.Equal(string.Empty, viewModel.StatusBar.WarningText);
        });

    [Fact]
    public Task StartUp_BackgroundLoopRunsItsFirstPassAsync() =>
        HeadlessShell.RunAsync(async (_, _, services) =>
        {
            // Nothing here asks for a pass: the loop's own first pass runs once start-up allows it.
            await HeadlessShell.SettleUntilAsync(() => services.Sync.LastReport != null);
            Assert.Equal(SyncProblem.Disabled, services.Sync.LastReport!.Problem);
        });

    [Fact]
    public Task PassWithUnhandledFilesOrFolderInsideData_SaysEachOncePerSessionAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, _) =>
        {
            FakeSync sync = new();
            viewModel.AttachSync(sync);

            await Task.Run(() => sync.Raise(Report(conflicts: 0, SyncProblem.None) with { Errors = 1, Unsyncable = 2 }));
            await HeadlessShell.SettleUntilAsync(() => viewModel.StatusBar.WarningText.Length > 0);
            Assert.Equal("Sync could not handle 3 file(s); see Settings > Folder sync.", viewModel.StatusBar.WarningText);

            viewModel.StatusBar.ClearMessage();
            await Task.Run(() => sync.Raise(Report(conflicts: 0, SyncProblem.None) with { Errors = 1 }));
            await HeadlessShell.PumpAsync(200);
            Assert.Equal(string.Empty, viewModel.StatusBar.WarningText);

            await Task.Run(() => sync.Raise(Report(conflicts: 0, SyncProblem.FolderInsideDataRoot)));
            await HeadlessShell.SettleUntilAsync(() => viewModel.StatusBar.WarningText.Length > 0);
            Assert.Equal(MainWindowViewModel.SYNC_FOLDER_INSIDE_DATA_MESSAGE, viewModel.StatusBar.WarningText);

            viewModel.StatusBar.ClearMessage();
            await Task.Run(() => sync.Raise(Report(conflicts: 0, SyncProblem.FolderInsideDataRoot)));
            await HeadlessShell.PumpAsync(200);
            Assert.Equal(string.Empty, viewModel.StatusBar.WarningText);
        });

    private static FolderSyncReport Report(int conflicts, SyncProblem problem) =>
        new(DateTime.UtcNow, 0, 0, conflicts, 0, 0, 0, 0, HasMore: false, problem, LastConflictPath: null);

    private sealed class FakeSync : IFolderSyncService
    {
        public SyncPreferences Preferences => throw new NotSupportedException();

        public FolderSyncReport? LastReport { get; private set; }

        public event EventHandler<FolderSyncReport>? PassCompleted;

        public Func<Guid, bool>? IsNoteBeingEdited { get; set; }

        public void Raise(FolderSyncReport report)
        {
            LastReport = report;
            PassCompleted?.Invoke(this, report);
        }

        public Task<SyncProblem> ConfigureAsync(SyncPreferences preferences, CancellationToken cancellationToken = default) =>
            Task.FromResult(SyncProblem.None);

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Start()
        {
        }

        public void RequestPass()
        {
        }

        public Task<FolderSyncReport> RunPassNowAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(FolderSyncReport.Disabled(DateTime.UtcNow));

        public Task<Guid?> FindMappedNoteAsync(string fullPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task StopAsync() => Task.CompletedTask;
    }
}
