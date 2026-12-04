using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using NotPad.Core.Instance;
using NotPad.Services;
using NotPad.ViewModels;
using NotPad.Views;

namespace NotPad;

/// <summary>Builds the composition root, opens the shell, and makes sure shutdown finishes.</summary>
/// <remarks>
/// <para>
/// <b>Startup is asynchronous and the window is shown first.</b> Building the services reads the
/// whole TextMate grammar corpus and runs the database migrations, which together take long
/// enough to be visible. Blocking the framework callback on that would show the user nothing at
/// all for that time, and doing it with <c>.Result</c> would deadlock against the dispatcher.
/// The window therefore appears immediately with no data context, and gets one when the work is
/// done.
/// </para>
/// <para>
/// <b>None of that work happens on the UI thread.</b> The window is visible from the first frame,
/// so anything synchronous behind it is a visible freeze that invites a click which then queues
/// behind it. <c>AppServices.InitializeAsync</c> has no UI dependency at all — it creates
/// directories, migrates and sweeps — so it runs on the pool.
/// </para>
/// <para>
/// <b>A failed start reports itself, and a corrupt database is recoverable.</b> The dialog names
/// the failure and the folder it happened in; for a corrupt database it also offers to move the
/// file aside and start fresh, because the alternative is an application that shows the same error
/// on every launch for ever and can only be fixed by editing the data folder by hand.
/// </para>
/// <para>
/// <b>Shutdown is owned by the shell window, not by this class.</b> If both cancelled the first
/// close they saw, a session end would run the whole stop/flush/save sequence twice.
/// </para>
/// </remarks>
public partial class App : Application
{
    private AppServices? _services;
    private MainWindowViewModel? _viewModel;
    private TrayIconService? _tray;
    private bool _shutdownHandled;

    /// <summary>Set when the shell has really closed; a shell hidden in the tray is not visible but still needs its close.</summary>
    private bool _mainWindowClosed;

    /// <summary>Set by the first step of shutdown; nothing re-shows the tray or runs a forwarded command after it.</summary>
    private bool _shutdownStarted;

    private EventHandler? _preferencesChangedHandler;
    private EventHandler? _commandQueuedHandler;
    private EventHandler? _hotkeyStatusHandler;

    /// <summary>True once the tracked shell window has closed. For tests.</summary>
    internal bool IsMainWindowClosed => _mainWindowClosed;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // The viewer is a second top-level with no owner, so the default "last window closes
            // the app" rule would keep the process alive behind a closed shell.
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;

            MainWindow window = new();
            desktop.MainWindow = window;

            // Before anything can await: a shell closed while the services are still being built must count as closed,
            // or the shutdown request asks a closed window to close again and the process never exits.
            TrackMainWindow(window);

            desktop.ShutdownRequested += OnShutdownRequested;
            desktop.Exit += OnExit;

            _ = StartAsync(desktop, window);
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Records the shell's real close, which <see cref="OnShutdownRequested"/> relies on.</summary>
    internal void TrackMainWindow(Window window) => window.Closed += (_, _) => _mainWindowClosed = true;

    /// <summary>The first argument that names an existing file, or null.</summary>
    /// <remarks>
    /// Anything else on the command line is ignored rather than refused: a file association can
    /// pass switches this build does not know about, and refusing to start over one would be worse
    /// than opening with no file. What kind of file it is decided further in, by the shell, which
    /// routes an attachment extension to the importer and the viewer rather than to the editor.
    /// </remarks>
    private static string? FindStartupFilePath(string[]? args)
    {
        if (args == null)
        {
            return null;
        }

        foreach (var argument in args)
        {
            if (!string.IsNullOrWhiteSpace(argument)
                && !string.Equals(argument, SingleInstanceChannel.QUICK_NOTE_ARGUMENT, StringComparison.Ordinal)
                && File.Exists(argument))
            {
                return argument;
            }
        }

        return null;
    }

    private async Task StartAsync(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window)
    {
        // Let the framework finish showing the window before any of the work below starts.
        await Task.Yield();

        AppServices? services = null;

        try
        {
            // Construction reads the embedded grammar corpus and opens no UI, so it belongs off
            // the UI thread; everything after the await is back on it.
            services = await Task.Run(() => new AppServices());
            if (_mainWindowClosed)
            {
                // The user closed the empty shell while the services were built: nothing has been opened, so let go.
                services.Dispose();
                return;
            }

            services.MainWindow = window;
            services.DialogOwner = window.GetDialogOwner;
            _services = services;
            NoteFormatStore.Configure(services.AppMeta);

            // The channel was opened before Avalonia, when there was no log yet; its one fail-open reason goes here.
            if (SingleInstanceChannel.Current is { } channel)
            {
                channel.Log = services.Log;
            }

            await InitializeStoreAsync(services);

            // Apply the persisted light/dark choice before the shell binds, so the first paint is right.
            await services.Theme.InitialiseAsync();

            StatusBarViewModel statusBar = new();
            if (services.RecoveredRecordingCount > 0)
            {
                statusBar.ShowStickyMessage(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{services.RecoveredRecordingCount} recording(s) from an interrupted session were saved to {services.RecoveredDirectory}. Use Capture > Import File to attach them."));
            }

            CaptureOptionsViewModel captureOptions = new(
                services.Capture, services.AppMeta, services.Dialogs, services.Log);

            AttachmentsPanelViewModel attachments = new(
                services.Attachments,
                services.Capture,
                services.Thumbnails,
                services.Clipboard,
                services.Shell,
                services.FileStore,
                services.Paths,
                services.Mp4Exporter,
                captureOptions,
                statusBar,
                services.Dialogs,
                services.Log);

            QuickNotesPanelViewModel quickNotes = new(services.QuickNoteRows, services.Dialogs, services.Log);

            _viewModel = new MainWindowViewModel(
                services.Notes,
                services.NoteRows,
                services.NoteFolders,
                services.AttachmentRows,
                services.AppMeta,
                services.Languages,
                services.FileStore,
                services.Codec,
                services.Thumbnails,
                services.Attachments,
                attachments,
                quickNotes,
                statusBar,
                captureOptions,
                services.Paths,
                services.Shell,
                services.Clipboard,
                services.Dialogs,
                services.Log);

            // Sync asks the shell which notes are being edited (from its own thread) and reports back through it.
            _viewModel.AttachSync(services.Sync);

            SpellingSettingsViewModel spelling = new(services.SpellingPreferences, services.Spelling, services.Log);
            FolderSyncSettingsViewModel sync = new(services.Sync, services.Dialogs, statusBar.ShowStickyMessage, services.Log);
            QuickNotesSettingsViewModel quickNoteSettings = new(_viewModel.NotesPreferences, services.Hotkeys, services.Log);
            EditorColorSettingsViewModel editorColor = new(services.AppMeta, services.Dialogs, services.Log);
            await editorColor.LoadAsync();
            _viewModel.Settings = new SettingsViewModel(
                services.Theme, captureOptions, spelling, sync, quickNoteSettings, editorColor, services.Dialogs, services.Log)
            {
                Shell = _viewModel
            };

            // The editor checks spelling with the shared checker while the global switch is on.
            var spellingPreferences = await services.SpellingPreferences.LoadAsync();
            _viewModel.Spelling = services.Spelling;
            _viewModel.IsSpellingEnabled = spellingPreferences.Enabled;
            var shell = _viewModel;
            spelling.EnabledChanged += (_, _) => shell.IsSpellingEnabled = spelling.IsEnabled;

            window.DataContext = _viewModel;

            // The chords are taken before the tabs load, so a press during start-up is queued, not lost: a jot
            // waits in the view model until the restored tabs are there to receive it.
            AttachGlobalHotkeys(services, window, captureOptions, attachments, statusBar, _viewModel.ToggleQuickCaptureCommand);
            _hotkeyStatusHandler = (_, _) => Dispatcher.UIThread.Post(() => ShowHotkeyProblem(services, statusBar));
            services.Hotkeys.StatusChanged += _hotkeyStatusHandler;
            ShowHotkeyProblem(services, statusBar);

            _tray = new TrayIconService(services.Log);
            _viewModel.ShutdownStarting += (_, _) => ReleaseForShutdown(services, window, shell);

            await _viewModel.InitializeAsync(FindStartupFilePath(desktop.Args));

            ApplyTray(window, _viewModel);
            _preferencesChangedHandler = (_, _) => Dispatcher.UIThread.Post(() => ApplyTray(window, shell));
            _viewModel.NotesPreferences.Changed += _preferencesChangedHandler;

            if (SingleInstanceChannel.Current is { } instance)
            {
                _commandQueuedHandler = (_, _) => Dispatcher.UIThread.Post(() => DrainInstanceCommands(instance, shell));
                instance.CommandQueued += _commandQueuedHandler;
                DrainInstanceCommands(instance, shell);
            }

            if (desktop.Args?.Contains(SingleInstanceChannel.QUICK_NOTE_ARGUMENT, StringComparer.Ordinal) == true)
            {
                _ = _viewModel.HandleInstanceCommandAsync(new InstanceCommand(InstanceCommandKind.QuickNote, null));
            }

            // Only now may the background sync loop run its first pass: the shell is subscribed to its results and the
            // database watcher is running, so a start-up conflict is shown and an import reaches the open tabs.
            services.AllowSyncPasses();

            // The settings sections read what is stored; the dictionary keeps loading in the background.
            await sync.LoadAsync();
            _ = LoadSpellingSettingsAsync(spelling, services);

            // Background: after everything the user can see, so the warm-up never delays the first paint or a click.
            Dispatcher.UIThread.Post(() => _ = shell.PrewarmQuickCaptureAsync(), DispatcherPriority.Background);

            // Fire-and-forget is safe: the warm-up logs its own failures and never faults.
            _ = services.Capture.WarmUpRecordingAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            services?.Log.Error("App - Startup failed.", exception);

            // Nothing will drain the channel now; a later launch must be told "did not answer" or take over, not
            // forward into a copy that is only showing an error.
            if (SingleInstanceChannel.Current is { } channel)
            {
                channel.StopListening();
            }

            await ShowStartupFailureAsync(window, services, exception);
        }
    }

    /// <summary>Shows the tray icon while "keep running in the tray" is on, and tells the shell whether it has one.</summary>
    private void ApplyTray(MainWindow window, MainWindowViewModel shell)
    {
        if (_tray == null || _shutdownHandled || _shutdownStarted)
        {
            return;
        }

        if (shell.NotesPreferences.Current.KeepRunningInTray)
        {
            _tray.Show(
                this,
                window.ShowFromTray,
                () => _ = shell.ShowQuickCaptureCommand.ExecuteAsync(null),
                ((IMainWindowView)window).RequestClose);
        }
        else
        {
            _tray.Hide();
        }

        // A tray that failed to appear must never let a close hide the only window, and where the tray may be invisible
        // (a Linux desktop without a tray host accepts the icon silently) a close is a real exit.
        shell.IsTrayAvailable = _tray.IsShown;
        shell.CanHideToTray = _tray.CanRestoreHiddenWindow;
    }

    /// <summary>Runs every command a second copy of the application forwarded, in arrival order.</summary>
    private void DrainInstanceCommands(SingleInstanceChannel channel, MainWindowViewModel shell)
    {
        while (!_shutdownStarted && channel.TryDequeue(out var command))
        {
            _ = shell.HandleInstanceCommandAsync(command);
        }
    }

    /// <summary>The first step of shutdown: nothing outside the app can start new work on it after this.</summary>
    private void ReleaseForShutdown(AppServices services, MainWindow window, MainWindowViewModel shell)
    {
        _shutdownStarted = true;
        if (_preferencesChangedHandler != null)
        {
            shell.NotesPreferences.Changed -= _preferencesChangedHandler;
        }

        if (_hotkeyStatusHandler != null)
        {
            services.Hotkeys.StatusChanged -= _hotkeyStatusHandler;
        }

        if (_commandQueuedHandler != null && SingleInstanceChannel.Current is { } queued)
        {
            queued.CommandQueued -= _commandQueuedHandler;
        }

        // Before the draft flush that follows, so nothing is typed into the box after it.
        window.PutAwayQuickCapture();
        services.Hotkeys.Dispose();
        _tray?.Hide();
        if (SingleInstanceChannel.Current is { } channel)
        {
            channel.StopListening();
        }
    }

    /// <summary>The spelling section waits for the dictionary; that never blocks start-up, and a failure is only logged.</summary>
    private static async Task LoadSpellingSettingsAsync(SpellingSettingsViewModel spelling, AppServices services)
    {
        try
        {
            await spelling.LoadAsync();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            services.Log.Error("App - The spelling settings could not be loaded.", exception);
        }
    }

    /// <summary>Hands a session-end or programmatic shutdown to the shell's own close pipeline.</summary>
    /// <remarks>
    /// <para>
    /// The window's <c>Closing</c> handler cancels the first close it sees regardless of who asked
    /// for it, runs the shutdown, and closes for real — which
    /// <see cref="ShutdownMode.OnMainWindowClose"/> turns into the process exit. Doing the work
    /// here as well ran every flush and every metadata write a second time, against a window the
    /// lifetime was already tearing down.
    /// </para>
    /// <para>
    /// <b>The shell is only asked to close while it still has a window.</b>
    /// <see cref="ShutdownMode.OnMainWindowClose"/> raises this event <i>because</i> the shell just
    /// closed, so cancelling that request and asking the same already-closed window to close again
    /// is a process that finishes all of its writes and then never exits. That is not theoretical:
    /// it is what the first version of this method did, and it was caught by running the
    /// application rather than by reading it.
    /// </para>
    /// </remarks>
    private void OnShutdownRequested(object? sender, ShutdownRequestedEventArgs e)
    {
        if (_shutdownHandled)
        {
            // The second request, which is the one that is allowed through and ends the process.
            return;
        }

        // Not IsVisible: a shell hidden in the tray is invisible but open, and it still owns the shutdown.
        if (!_mainWindowClosed && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } window })
        {
            _shutdownHandled = true;
            e.Cancel = true;
            window.Close();
            return;
        }

        // Either the shell has already closed — this is the shutdown its own close triggered — or
        // there was never one to ask. ShutdownAsync is single-shot, so calling it here costs
        // nothing if the window's pipeline already ran it, and is the only chance to run it at all
        // if nothing did.
        _shutdownHandled = true;
        e.Cancel = true;
        _ = CompleteShutdownAsync();
    }

    private async Task CompleteShutdownAsync()
    {
        try
        {
            if (_viewModel != null)
            {
                await _viewModel.ShutdownAsync();
            }
        }
        catch (Exception exception)
        {
            // Nothing above can catch this, and the process must still be allowed to exit.
            _services?.Log.Error("App - Shutdown did not complete cleanly.", exception);
        }
        finally
        {
            try
            {
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                {
                    _ = desktop.TryShutdown();
                }
            }
            catch (Exception shutdownFailure)
            {
                // A throw inside a finally is not caught by the handler above it, and this method
                // runs unawaited, so it would surface as an unobserved task exception.
                _services?.Log.Error("App - The lifetime refused to shut down.", shutdownFailure);
            }
        }
    }

    private void OnExit(object? sender, ControlledApplicationLifetimeExitEventArgs e)
    {
        _viewModel?.Settings?.Spelling.Dispose();
        _viewModel?.Settings?.Sync.Dispose();
        _viewModel?.Settings?.QuickNotes.Dispose();
        _tray?.Dispose();
        _viewModel?.Dispose();
        _services?.Dispose();
    }
}
