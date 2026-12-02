using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Hotkeys;
using NotPad.Core.Instance;
using NotPad.Services;
using NotPad.ViewModels;
using NotPad.Views;
using NotPad.Views.Dialogs;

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
/// <b>Shutdown is owned by the shell window, not by this class.</b> Both used to cancel the first
/// close they saw, with no shared flag, so a session end ran the entire sequence twice: the
/// recording stop, an autosave flush of every open tab, three metadata writes and a bounds write.
/// </para>
/// </remarks>
public partial class App : Application
{
    /// <summary>Suffix for a database moved aside after the user chose to start fresh.</summary>
    private const string CORRUPT_DATABASE_SUFFIX_FORMAT = ".corrupt-yyyyMMdd-HHmmss";

    /// <summary>The SQLite side files that must travel with the database when it is moved.</summary>
    private static readonly string[] _databaseSideCarSuffixes = ["-wal", "-shm"];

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

    /// <summary>A chord that could not be taken system-wide is said on the status strip, never silently.</summary>
    private static void ShowHotkeyProblem(AppServices services, StatusBarViewModel statusBar)
    {
        if (services.Hotkeys.Problem is { } problem)
        {
            statusBar.ShowStickyMessage(problem);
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

    /// <summary>Takes the chords system-wide, once the shell is ready to act on them.</summary>
    /// <remarks>
    /// <para>
    /// <b>The command objects are the same ones the key bindings use.</b> A hotkey press and a
    /// keystroke inside the window therefore go through one code path with one
    /// <c>CanExecute</c> guard, rather than two that can disagree about whether a recording is
    /// already running.
    /// </para>
    /// <para>
    /// <b>No screen capture costs the capture chords only.</b> Quick capture needs no capture
    /// backend, so it is still taken system-wide; skipping every chord here used to leave a session
    /// without screen capture with no way to jot from another application at all.
    /// </para>
    /// </remarks>
    private static void AttachGlobalHotkeys(
        AppServices services,
        MainWindow window,
        CaptureOptionsViewModel captureOptions,
        AttachmentsPanelViewModel attachments,
        StatusBarViewModel statusBar,
        ICommand quickCaptureCommand)
    {
        if (!captureOptions.IsSupported)
        {
            services.Log.Info(
                $"App - capture chords skipped because capture is unavailable - Reason={captureOptions.UnsupportedReason}");
            statusBar.ShowStickyMessage(
                $"Screenshot and recording shortcuts work only inside {AppConstants.APP_NAME} in this session because "
                + $"screen capture is unavailable. {AppConstants.SHORTCUT_QUICK_CAPTURE} still opens quick capture from anywhere.");
        }

        services.Hotkeys.Attach(
            window,
            BuildHotkeyCommands(
                captureOptions.IsSupported,
                attachments.TakeScreenshotCommand,
                attachments.ToggleRecordingCommand,
                quickCaptureCommand),
            statusBar.ShowStickyMessage);
    }

    /// <summary>The command behind each chord this session should take system-wide.</summary>
    /// <remarks>
    /// Quick capture is always present; the chords that need screen capture are present only when
    /// it is supported.
    /// </remarks>
    internal static IReadOnlyDictionary<GlobalHotkey, ICommand> BuildHotkeyCommands(
        bool captureSupported,
        ICommand screenshot,
        ICommand recording,
        ICommand quickCapture)
    {
        Dictionary<GlobalHotkey, ICommand> commands = new() { [GlobalHotkey.QuickCapture] = quickCapture };

        if (!captureSupported)
        {
            return commands;
        }

        commands[GlobalHotkey.Screenshot] = screenshot;
        commands[GlobalHotkey.ToggleRecording] = recording;

        return commands;
    }

    /// <summary>Migrates and reconciles the data folder, offering recovery for a corrupt database.</summary>
    /// <remarks>
    /// <para>
    /// <b>The database is moved aside, never deleted.</b> A corrupt file may still be recoverable
    /// by a tool the user has and this application does not, and "never deletes it silently" is
    /// what the failure-mode table promises. The write-ahead log and the shared-memory file travel
    /// with it: leaving them behind would let a stale WAL be replayed into the fresh database.
    /// </para>
    /// <para>
    /// The startup sweep needs no special case on the fresh run. It refuses outright when the
    /// keep-set is empty while attachment files exist, which is exactly the shape a brand-new
    /// database has — so the user's screenshots survive the recovery.
    /// </para>
    /// </remarks>
    private static async Task InitializeStoreAsync(AppServices services)
    {
        try
        {
            await Task.Run(() => services.InitializeAsync());
            return;
        }
        catch (DataStoreException dataStore) when (dataStore.Failure == DataStoreFailure.Corrupt)
        {
            services.Log.Error("App - The database could not be opened and appears to be corrupt.", dataStore);

            var startFresh = await services.Dialogs.ConfirmAsync(
                "The notes database cannot be read",
                $"{dataStore.Message}{Environment.NewLine}{Environment.NewLine}"
                + $"{services.Paths.DatabasePath}{Environment.NewLine}{Environment.NewLine}"
                + "It can be moved aside and a new, empty one created. The file is kept, not deleted, "
                + "and your screenshots and recordings in the attachments folder are left untouched.",
                "Start fresh",
                "Quit",
                destructive: false);

            if (!startFresh)
            {
                throw;
            }

            MoveDatabaseAside(services);
        }

        // A second failure has no recovery left to offer and surfaces as the startup error dialog.
        await Task.Run(() => services.InitializeAsync());

        services.Log.Warn(
            $"App - Started with a fresh database after the previous one was moved aside. CreatedThisRun={services.Migrator.CreatedDatabaseThisRun}");

        await services.Dialogs.ShowErrorAsync(
            "A new database was created",
            $"The unreadable database was renamed and left in {services.Paths.RootDirectory}. "
            + "Your notes are not in the new one, but your attachment files were not touched.");
    }

    private static void MoveDatabaseAside(AppServices services)
    {
        var suffix = DateTime.Now.ToString(CORRUPT_DATABASE_SUFFIX_FORMAT, CultureInfo.InvariantCulture);
        var databasePath = services.Paths.DatabasePath;

        File.Move(databasePath, databasePath + suffix);
        services.Log.Warn($"App - The corrupt database was moved aside. Suffix={suffix}");

        foreach (var sideCar in _databaseSideCarSuffixes)
        {
            var sideCarPath = databasePath + sideCar;

            try
            {
                if (File.Exists(sideCarPath))
                {
                    File.Move(sideCarPath, sideCarPath + suffix);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // A side file that will not move is not fatal on its own — SQLite recreates both —
                // but a stale one left beside a fresh database could be replayed into it, so the
                // user is told rather than left with a silent risk.
                services.Log.Error($"App - A database side file could not be moved aside. Suffix={sideCar}", exception);
            }
        }
    }

    /// <summary>Reports a start that could not be completed. Never throws, whatever happens.</summary>
    private async Task ShowStartupFailureAsync(MainWindow window, AppServices? services, Exception exception)
    {
        var dataFolder = services?.Paths.RootDirectory ?? "(the data folder could not be resolved)";

        var message = exception is DataStoreException dataStore
            ? dataStore.Message
            : $"{AppConstants.APP_NAME} could not start. {exception.Message}";

        try
        {
            ErrorDialog dialog = new(
                $"{AppConstants.APP_NAME} could not start",
                $"{message}{Environment.NewLine}{Environment.NewLine}Data folder: {dataFolder}",
                exception.ToString());

            await dialog.ShowDialog(window);
        }
        catch (Exception dialogFailure)
        {
            // Anything at all: the shell window may not be in a state that can own a modal, or the
            // dialog's own construction may fail on a platform with no font stack. This method is
            // awaited from inside a catch block that nothing encloses, so a throw here becomes an
            // unobserved task exception and the user gets an empty window that never fills in.
            Console.Error.WriteLine($"{AppConstants.APP_NAME}: {message}");
            Console.Error.WriteLine(dialogFailure.ToString());
            services?.Log.Error("App - The startup failure could not be shown.", dialogFailure);
        }
        finally
        {
            try
            {
                window.Close();
            }
            catch (Exception closeFailure)
            {
                services?.Log.Error("App - The shell window could not be closed after a failed start.", closeFailure);
            }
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
