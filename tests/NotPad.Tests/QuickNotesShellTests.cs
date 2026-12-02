using Avalonia.Controls;
using Avalonia.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Instance;
using NotPad.Core.Models;
using NotPad.Core.Storage;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The quick-note wiring in the real shell, off-screen: external changes, warm-up, shutdown, the tray and IPC.</summary>
public sealed class QuickNotesShellTests
{
    private const int SETTLE_MS = 200;

    [Fact]
    public Task QuickNoteInsertedByAnotherWriter_AppearsWithoutATabSwitchAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = viewModel.SelectedTab!.Id;
            await HeadlessShell.SettleUntilAsync(() => viewModel.QuickNotes.NoteId == noteId);

            // A second repository on its own connections, as the MCP server writes.
            QuickNoteRepository other = new(new NotPadDbContextFactory(services.Paths));
            await other.InsertAsync(
                new QuickNote { NoteId = noteId, Text = "from elsewhere", CreatedUtc = DateTime.UtcNow },
                CancellationToken.None);

            await HeadlessShell.SettleUntilAsync(() => viewModel.QuickNotes.Items.Count == 1);
        });

    [Fact]
    public Task F10_FocusesACard_EscapeReturnsToTheEditorAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            var noteId = viewModel.SelectedTab!.Id;
            await HeadlessShell.SettleUntilAsync(() => viewModel.QuickNotes.NoteId == noteId);
            await viewModel.QuickNotes.AddAsync(noteId, "a card", CancellationToken.None);
            if (viewModel.IsQuickNotesVisible)
            {
                await viewModel.ToggleQuickNotesCommand.ExecuteAsync(null);
            }

            HeadlessShell.Press(window, PhysicalKey.F10, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => FocusedDataContext(window) is QuickNoteItemViewModel);
            Assert.Equal(RightPanelTab.QuickNotes, viewModel.RightPanel.SelectedTab);

            // Esc first clears a selection, if focusing selected the card; with none it hands the keyboard back.
            if (viewModel.QuickNotes.HasSelection)
            {
                HeadlessShell.Press(window, PhysicalKey.Escape, RawInputModifiers.None);
            }

            HeadlessShell.Press(window, PhysicalKey.Escape, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => window.EditorHost.IsKeyboardFocusWithin);
        });

    [Fact]
    public Task Prewarm_BuildsTheBoxWithoutShowingItAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            await viewModel.PrewarmQuickCaptureAsync();

            Assert.NotNull(viewModel.QuickCaptureIfBuilt);
            var box = window.QuickCaptureWindowIfBuilt;
            Assert.NotNull(box);
            Assert.False(box.IsVisible);
        });

    [Fact]
    public async Task FirstShowAfterPrewarm_ReadsNothingFromTheDatabaseAsync()
    {
        CountingAppMeta? counting = null;
        await HeadlessShell.RunAsync(
            async (window, viewModel, _) =>
            {
                await viewModel.PrewarmQuickCaptureAsync();
                await HeadlessShell.PumpAsync(SETTLE_MS);
                counting!.Reads = 0;

                await viewModel.ShowQuickCaptureCommand.ExecuteAsync(null);
                await HeadlessShell.SettleUntilAsync(() => window.QuickCaptureWindowIfBuilt?.IsVisible == true);

                Assert.Equal(0, counting.Reads);
                window.QuickCaptureWindowIfBuilt!.HideBox(restoreFocus: false);
            },
            dialogs: null,
            wrapAppMeta: inner => counting = new CountingAppMeta(inner));
    }

    [Fact]
    public Task Shutdown_SavesACardLeftInEditAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var noteId = viewModel.SelectedTab!.Id;
            await HeadlessShell.SettleUntilAsync(() => viewModel.QuickNotes.NoteId == noteId);
            await viewModel.QuickNotes.AddAsync(noteId, "first draft", CancellationToken.None);
            var card = Assert.Single(viewModel.QuickNotes.Items);
            card.BeginEditCommand.Execute(null);
            card.EditText = "rewritten, never confirmed";

            await viewModel.ShutdownAsync();

            var stored = await services.QuickNoteRows.ListForNoteAsync(noteId, CancellationToken.None);
            Assert.Equal("rewritten, never confirmed", Assert.Single(stored).Text);
        });

    [Fact]
    public Task Shutdown_FlushesTheDraftAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();
            capture.Text = "unsent words";

            await viewModel.ShutdownAsync();

            using QuickNoteDraftStore drafts = new(services.Paths, NullLogSink.Instance);
            Assert.Equal("unsent words", await drafts.LoadAsync(CancellationToken.None));
        });

    [Fact]
    public Task HideToTray_KeepsHotkeysAndTheShellAliveAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, services) =>
        {
            await EnableTrayAsync(viewModel);
            var shutdownStarted = false;
            viewModel.ShutdownStarting += (_, _) => shutdownStarted = true;
            var hotkeyActive = services.Hotkeys.IsQuickCaptureActive;

            await window.HideToTrayAsync();
            await HeadlessShell.PumpAsync(SETTLE_MS);

            Assert.False(window.IsVisible);
            Assert.False(shutdownStarted);
            Assert.Equal(hotkeyActive, services.Hotkeys.IsQuickCaptureActive);
            Assert.Single(viewModel.OpenTabs);

            // A dialog while hidden brings the shell back first, so it is never owned by an invisible window.
            Assert.Same(window, window.GetDialogOwner());
            Assert.True(window.IsVisible);
        });

    [Fact]
    public Task KeepRunningInTray_NoReliableTray_CloseIsARealExitAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, _) =>
        {
            await EnableTrayAsync(viewModel);
            viewModel.CanHideToTray = false;

            // A tray that may be invisible is never the only way back, and a minimise is ignored by tiling compositors.
            Assert.False(viewModel.KeepRunningInTray);
            Assert.False(MainWindow.ShouldHideToTray(WindowCloseReason.WindowClosing, false, viewModel.KeepRunningInTray, false));
        });

    [Fact]
    public Task EnsureQuickCapture_ConcurrentCallers_ShareOneLoadedBoxAsync() =>
        HeadlessShell.RunAsync(async (_, viewModel, services) =>
        {
            using (QuickNoteDraftStore drafts = new(services.Paths, NullLogSink.Instance))
            {
                await drafts.SaveAsync("saved earlier", CancellationToken.None);
            }

            var first = viewModel.EnsureQuickCaptureAsync();
            var second = viewModel.EnsureQuickCaptureAsync();

            Assert.Same(await first, await second);
            Assert.Same(await first, viewModel.QuickCaptureIfBuilt);
            Assert.Equal("saved earlier", (await first).Text);
        });

    [Fact]
    public Task ShutdownStarting_NoNewBoxAfterwardsAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            await viewModel.ShutdownAsync();

            await viewModel.HandleInstanceCommandAsync(new InstanceCommand(InstanceCommandKind.QuickNote, Path: null));
            await viewModel.ShowQuickCaptureCommand.ExecuteAsync(null);
            await HeadlessShell.PumpAsync(SETTLE_MS);

            Assert.NotEqual(true, window.QuickCaptureWindowIfBuilt?.IsVisible);
        });

    [Fact]
    public Task MainWindowClosedBeforeStartFinished_CountsAsClosedAsync() =>
        HeadlessShell.RunAsync(async (_, _, _) =>
        {
            // A second, bare shell, as App creates it before any service exists.
            App app = new();
            MainWindow bare = new();
            app.TrackMainWindow(bare);
            bare.Show();

            bare.Close();

            await HeadlessShell.SettleUntilAsync(() => app.IsMainWindowClosed);
        });

    [Fact]
    public Task ExitWhileHidden_RunsTheFullShutdownAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            await EnableTrayAsync(viewModel);
            var shutdownStarted = false;
            var closed = false;
            viewModel.ShutdownStarting += (_, _) => shutdownStarted = true;
            window.Closed += (_, _) => closed = true;
            await window.HideToTrayAsync();

            // The tray's Exit: a programmatic close, which never hides.
            ((IMainWindowView)window).RequestClose();

            await HeadlessShell.SettleUntilAsync(() => closed);
            Assert.True(shutdownStarted);
        });

    [Fact]
    public Task InstanceCommand_QuickNote_OpensTheBoxAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            await viewModel.HandleInstanceCommandAsync(new InstanceCommand(InstanceCommandKind.QuickNote, Path: null));

            await HeadlessShell.SettleUntilAsync(() => window.QuickCaptureWindowIfBuilt?.IsVisible == true);
            window.QuickCaptureWindowIfBuilt!.HideBox(restoreFocus: false);
        });

    [Fact]
    public async Task InstanceCommand_Open_OpensTheFileAndShowsTheShellAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "notpad-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "forwarded.txt");
        await File.WriteAllTextAsync(path, "forwarded body");
        try
        {
            await HeadlessShell.RunAsync(async (window, viewModel, _) =>
            {
                window.Hide();

                await viewModel.HandleInstanceCommandAsync(new InstanceCommand(InstanceCommandKind.Open, path));

                await HeadlessShell.SettleUntilAsync(() => viewModel.OpenTabs.Count == 2);
                Assert.True(window.IsVisible);
                Assert.Equal(path, viewModel.SelectedTab?.LinkedFilePath, ignoreCase: true);
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public Task InstanceCommand_OpenMissingFile_ShowsTheShellOnlyAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            window.Hide();
            var missing = Path.Combine(Path.GetTempPath(), "notpad-tests", Guid.NewGuid().ToString("N"), "gone.txt");

            await viewModel.HandleInstanceCommandAsync(new InstanceCommand(InstanceCommandKind.Open, missing));
            await HeadlessShell.PumpAsync(SETTLE_MS);

            Assert.True(window.IsVisible);
            Assert.Single(viewModel.OpenTabs);
        });

    private static object? FocusedDataContext(Window window) =>
        (window.FocusManager?.GetFocusedElement() as Control)?.DataContext;

    /// <summary>The tray is shown and the notice was already seen, so a close hides without asking.</summary>
    private static async Task EnableTrayAsync(MainWindowViewModel viewModel)
    {
        viewModel.IsTrayAvailable = true;
        viewModel.CanHideToTray = true;
        await viewModel.NotesPreferences.UpdateAsync(
            preferences =>
            {
                preferences.KeepRunningInTray = true;
                preferences.TrayNoticeShown = true;
            },
            CancellationToken.None);
        Assert.True(viewModel.KeepRunningInTray);
    }

    /// <summary>Counts every read of the metadata store; writes pass straight through.</summary>
    private sealed class CountingAppMeta(IAppMetaRepository inner) : IAppMetaRepository
    {
        public int Reads { get; set; }

        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default)
        {
            Reads++;
            return inner.GetAsync(key, cancellationToken);
        }

        public Task SetAsync(string key, string? value, CancellationToken cancellationToken = default) =>
            inner.SetAsync(key, value, cancellationToken);

        public Task<T?> GetJsonAsync<T>(string key, CancellationToken cancellationToken = default) where T : class
        {
            Reads++;
            return inner.GetJsonAsync<T>(key, cancellationToken);
        }

        public Task SetJsonAsync<T>(string key, T value, CancellationToken cancellationToken = default) where T : class =>
            inner.SetJsonAsync(key, value, cancellationToken);
    }
}
