using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Hotkeys;
using NotPad.Services;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The real settings window, off-screen: it scrolls instead of growing past 760 px, and the new sections are bound.</summary>
public sealed class SettingsWindowHeadlessTests
{
    private const double MAX_WINDOW_HEIGHT = 760;
    private const string WAYLAND_REASON = "Wayland does not allow system-wide shortcuts.";
    private const string WARNING_CLASS = "warning";

    [Fact]
    public Task Window_FitsAndScrollsAt760Async() => RunAsync(async (window, _) =>
    {
        Assert.Equal(MAX_WINDOW_HEIGHT, window.MaxHeight);
        Assert.True(window.Bounds.Height <= MAX_WINDOW_HEIGHT);

        // On a short screen the sections scroll and the Close button stays in view.
        window.MaxHeight = 300;
        await HeadlessShell.SettleUntilAsync(() => window.Bounds.Height <= 300);
        var scroller = window.FindControl<ScrollViewer>("SettingsScroller")!;
        await HeadlessShell.SettleUntilAsync(() => scroller.Extent.Height > scroller.Viewport.Height);
        var close = window.FindControl<Button>("CloseButton")!;
        Assert.True(close.IsEffectivelyVisible);
        Assert.True(close.TranslatePoint(new Point(0, close.Bounds.Height), window)!.Value.Y <= window.Bounds.Height + 0.5);
    });

    [Fact]
    public Task SpellAndSyncSectionsBoundAsync() => RunAsync(async (window, settings) =>
    {
        var spellBox = window.FindControl<CheckBox>("SpellingCheckBox")!;
        Assert.Equal(settings.Spelling.IsEnabled, spellBox.IsChecked);
        spellBox.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(settings.Spelling.IsEnabled);
        Assert.Equal(settings.Spelling.StatusText, window.FindControl<TextBlock>("SpellingStatus")!.Text);

        settings.Sync.FolderPath = "D:\\Mirror";
        settings.Sync.ErrorText = "Choose a folder first.";
        await HeadlessShell.PumpAsync(40);

        Assert.Equal("D:\\Mirror", window.FindControl<TextBox>("SyncFolderPath")!.Text);
        var error = window.FindControl<TextBlock>("SyncError")!;
        Assert.True(error.IsVisible);
        Assert.Equal("Choose a folder first.", error.Text);

        window.FindControl<CheckBox>("SyncEnabledCheckBox")!.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(settings.Sync.IsEnabled);
    });

    [Fact]
    public Task QuickNotesSection_ShowsTheHotkeyProblemAsync() => RunAsync(
        async (window, settings) =>
        {
            await HeadlessShell.PumpAsync(10);
            var status = window.FindControl<TextBlock>("HotkeyStatus")!;

            Assert.True(settings.QuickNotes.HasHotkeyProblem);
            Assert.Contains(WAYLAND_REASON, status.Text);
            Assert.Contains(AppConstants.QUICK_NOTE_COMMAND_LINE_HINT, status.Text);
            Assert.Contains(WARNING_CLASS, status.Classes);
        },
        new UnsupportedBackend(WAYLAND_REASON));

    [Fact]
    public Task QuickNotesSection_TogglesPersistAsync() => RunAsync(async (window, settings) =>
    {
        var tray = window.FindControl<CheckBox>("KeepRunningInTrayCheckBox")!;
        var stamp = window.FindControl<CheckBox>("StampJotsCheckBox")!;
        Assert.True(tray.IsChecked);
        Assert.False(stamp.IsChecked);

        tray.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        await settings.QuickNotes.LastSave;
        stamp.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        await settings.QuickNotes.LastSave;
        await HeadlessShell.PumpAsync(10);

        Assert.False(settings.QuickNotes.KeepRunningInTray);
        Assert.True(settings.QuickNotes.StampJots);
        Assert.False(tray.IsChecked);
        Assert.True(stamp.IsChecked);
    });

    private static Task RunAsync(Func<SettingsWindow, SettingsViewModel, Task> body, IGlobalHotkeyBackend? hotkeyBackend = null) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                ScriptedDialogs dialogs = new();
                using SpellingSettingsViewModel spelling = new(services.SpellingPreferences, services.Spelling, services.Log);
                using FolderSyncSettingsViewModel sync = new(services.Sync, dialogs, _ => { }, services.Log);
                CaptureOptionsViewModel capture = new(services.Capture, services.AppMeta, dialogs, services.Log);
                using NotesPreferencesStore preferences = new(services.AppMeta, services.Log);
                await preferences.LoadAsync();
                using GlobalHotkeyService hotkeys = new(new BackendFactory(hotkeyBackend ?? new UnsupportedBackend(reason: null)), services.Log);
                using QuickNotesSettingsViewModel quickNotes = new(preferences, hotkeys, services.Log);
                SettingsViewModel settings = new(services.Theme, capture, spelling, sync, quickNotes, new EditorColorSettingsViewModel(services.AppMeta, dialogs, services.Log), dialogs, services.Log);
                await spelling.LoadAsync();

                SettingsWindow window = new() { DataContext = settings };
                if (hotkeyBackend != null)
                {
                    hotkeys.Attach(window, new Dictionary<GlobalHotkey, ICommand>(), _ => { });
                }

                window.Show();
                try
                {
                    await HeadlessShell.PumpAsync(40);
                    await body(window, settings);
                }
                finally
                {
                    window.Close();
                }

                // A fresh store over the same database sees what the switches wrote.
                if (preferences.Current.StampJots)
                {
                    using NotesPreferencesStore reloaded = new(services.AppMeta, services.Log);
                    await reloaded.LoadAsync();
                    Assert.True(reloaded.Current.StampJots);
                    Assert.False(reloaded.Current.KeepRunningInTray);
                }

                return true;
            },
            CancellationToken.None);

    private sealed class BackendFactory(IGlobalHotkeyBackend backend) : IGlobalHotkeyBackendFactory
    {
        public IGlobalHotkeyBackend Create() => backend;
    }

    /// <summary>A desktop that refuses system-wide shortcuts, as Wayland does.</summary>
    private sealed class UnsupportedBackend(string? reason) : IGlobalHotkeyBackend
    {
        public event EventHandler<GlobalHotkey>? Pressed
        {
            add { }
            remove { }
        }

        public bool IsSupported => false;

        public string? UnsupportedReason => reason;

        public GlobalHotkeyRegistration Register(nint windowHandle, IReadOnlyCollection<GlobalHotkey> hotkeys) =>
            GlobalHotkeyRegistration.Complete;

        public bool TryHandleNativeMessage(uint message, nint wParam) => false;

        public void Dispose()
        {
        }
    }
}
