using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Models;
using NotPad.Services;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The real shell window, started off-screen for a test, with the key and wait helpers the shell tests share.</summary>
internal static class HeadlessShell
{
    private const int SETTLE_STEP_MS = 20;
    private const int SETTLE_LIMIT_MS = 15000;

    /// <summary>Runs <paramref name="body"/> against a fresh shell on the headless UI thread, then shuts it down.</summary>
    public static Task RunAsync(Func<MainWindow, MainWindowViewModel, AppServices, Task> body) => RunAsync(body, dialogs: null);

    /// <summary>As <see cref="RunAsync(Func{MainWindow, MainWindowViewModel, AppServices, Task})"/>, with the shell's dialogs replaced (null keeps the real ones).</summary>
    public static Task RunAsync(Func<MainWindow, MainWindowViewModel, AppServices, Task> body, IDialogService? dialogs) =>
        RunAsync(body, dialogs, wrapAppMeta: null);

    /// <summary>As above, with the shell's metadata store wrapped (for counting reads); null keeps the real one.</summary>
    public static Task RunAsync(
        Func<MainWindow, MainWindowViewModel, AppServices, Task> body,
        IDialogService? dialogs,
        Func<IAppMetaRepository, IAppMetaRepository>? wrapAppMeta) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var (window, viewModel, services) = await StartAsync(dialogs, wrapAppMeta);
                try
                {
                    await SettleUntilAsync(() => viewModel.OpenTabs.Count == 1);
                    await body(window, viewModel, services);
                }
                finally
                {
                    await viewModel.ShutdownAsync();
                    window.Close();
                    viewModel.Dispose();
                    services.Dispose();
                }

                // Dispatch has no Func<Task> overload; returning a value keeps the whole body awaited.
                return true;
            },
            CancellationToken.None);

    public static async Task<(MainWindow Window, MainWindowViewModel ViewModel, AppServices Services)> StartAsync(
        IDialogService? dialogs = null,
        Func<IAppMetaRepository, IAppMetaRepository>? wrapAppMeta = null,
        Func<INoteRepository, INoteRepository>? wrapNoteRows = null,
        IAppPaths? paths = null,
        bool initialize = true)
    {
        AppServices services = new();
        await services.InitializeAsync(CancellationToken.None);

        MainWindow window = new() { Width = 1100, Height = 700 };
        services.MainWindow = window;
        services.DialogOwner = window.GetDialogOwner;
        services.WindowShowing = window.FindWindowShowing;

        StatusBarViewModel statusBar = new();
        CaptureOptionsViewModel captureOptions = new(services.Capture, services.AppMeta, services.Dialogs, services.Log);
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

        MainWindowViewModel viewModel = new(
            services.Notes,
            wrapNoteRows?.Invoke(services.NoteRows) ?? services.NoteRows,
            services.NoteFolders,
            services.AttachmentRows,
            wrapAppMeta?.Invoke(services.AppMeta) ?? services.AppMeta,
            services.Languages,
            services.FileStore,
            services.Codec,
            services.Thumbnails,
            services.Attachments,
            services.RecordingEdits,
            attachments,
            quickNotes,
            statusBar,
            captureOptions,
            paths ?? services.Paths,
            services.Shell,
            services.Clipboard,
            dialogs ?? services.Dialogs,
            services.Log);

        // As the composition root does: sync asks the shell about open tabs, and the editor gets the spell checker.
        viewModel.AttachSync(services.Sync);
        viewModel.Spelling = services.Spelling;
        viewModel.IsSpellingEnabled = (await services.SpellingPreferences.LoadAsync()).Enabled;

        // As App does, minus the system-wide chords (a test must never take the user's real hotkeys), the tray and
        // the instance channel: shutdown lets the hotkey service go first.
        viewModel.ShutdownStarting += (_, _) => services.Hotkeys.Dispose();

        window.DataContext = viewModel;
        window.Show();
        if (!initialize)
        {
            // A shell still starting up: shown, but nothing restored yet.
            return (window, viewModel, services);
        }

        await viewModel.InitializeAsync(null);
        // The quick-note tests were written against the Inbox target; the shipped default is the current note.
        await viewModel.NotesPreferences.UpdateAsync(preferences =>
        {
            preferences.CaptureTarget = QuickCaptureTarget.Inbox;
            preferences.TargetPicked = true;
        });
        services.AllowSyncPasses();
        return (window, viewModel, services);
    }

    public static void Press(Window window, PhysicalKey key, RawInputModifiers modifiers)
    {
        FocusWithin(window);
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Brings keyboard focus back to <paramref name="window"/> when it is in another window.
    /// </summary>
    /// <remarks>
    /// The headless platform has one keyboard for every window, and a key goes to whatever holds focus, not to the window
    /// it was pressed on. Test classes share the UI thread, so while one test waits, another test's window can open and
    /// take focus; the first test's next key would then land in that window. A user's keys always go to the window they
    /// are looking at, so the test's do too.
    /// </remarks>
    public static void FocusWithin(Window window)
    {
        if (window.FocusManager?.GetFocusedElement() is Visual focused && TopLevel.GetTopLevel(focused) == window)
        {
            return;
        }

        window.Focus();
        Dispatcher.UIThread.RunJobs();
    }

    public static bool IsFocused(Window window, string name) =>
        window.FocusManager?.GetFocusedElement() is Control { Name: { } focused } && focused == name;

    /// <summary>Pumps the UI thread until <paramref name="condition"/> holds; database work completes on the pool.</summary>
    public static async Task SettleUntilAsync(Func<bool> condition)
    {
        for (var waited = 0; waited < SETTLE_LIMIT_MS; waited += SETTLE_STEP_MS)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            await Task.Delay(SETTLE_STEP_MS);
        }

        Assert.True(condition(), "The shell did not reach the expected state in time.");
    }

    /// <summary>
    /// Presses <paramref name="key"/> and pumps until <paramref name="condition"/> holds, pressing it again whenever another
    /// test's window has taken the keyboard away before the key's effect showed (see <see cref="FocusWithin"/>).
    /// </summary>
    public static async Task PressUntilAsync(Window window, PhysicalKey key, RawInputModifiers modifiers, Func<bool> condition)
    {
        Press(window, key, modifiers);
        for (var waited = 0; waited < SETTLE_LIMIT_MS; waited += SETTLE_STEP_MS)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            if (!window.IsKeyboardFocusWithin)
            {
                Press(window, key, modifiers);
            }

            await Task.Delay(SETTLE_STEP_MS);
        }

        Assert.True(condition(), "The shell did not reach the expected state in time.");
    }

    /// <summary>Pumps the UI thread for <paramref name="milliseconds"/>, letting debounces and the watcher run.</summary>
    public static async Task PumpAsync(int milliseconds)
    {
        for (var waited = 0; waited < milliseconds; waited += SETTLE_STEP_MS)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(SETTLE_STEP_MS);
        }

        Dispatcher.UIThread.RunJobs();
    }
}
