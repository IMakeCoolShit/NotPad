using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core;
using NotPad.Models;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The settings window's quick notes section: the tray switch, the jot time stamp, and whether the chord works.</summary>
/// <remarks>
/// <para>
/// <b>The switches read the shared store live rather than copying it.</b> This view model is built before the shell
/// loads <see cref="NotesPreferencesStore"/>, so a copy taken at construction would show the defaults; reading
/// <see cref="NotesPreferencesStore.Current"/> on every get, and re-raising on <see cref="NotesPreferencesStore.Changed"/>,
/// shows whatever the box, the tray or this window last wrote.
/// </para>
/// <para>
/// <b>Not a <see cref="ViewModelBase"/>.</b> The store never throws on save (it logs and keeps the change), so there is no
/// failure to put in a dialog.
/// </para>
/// </remarks>
internal sealed class QuickNotesSettingsViewModel : ObservableObject, IDisposable
{
    private const string UNAVAILABLE_TEXT = "Quick note shortcut is not available.";

    private readonly NotesPreferencesStore _preferences;
    private readonly GlobalHotkeyService _hotkeys;
    private readonly ILogSink _log;
    private bool _disposed;

    // An explicit constructor because it subscribes to both services' events, which Dispose undoes.
    public QuickNotesSettingsViewModel(NotesPreferencesStore preferences, GlobalHotkeyService hotkeys, ILogSink log)
    {
        _preferences = preferences;
        _hotkeys = hotkeys;
        _log = log;
        _preferences.Changed += OnPreferencesChanged;
        _hotkeys.StatusChanged += OnHotkeyStatusChanged;
    }

    /// <summary>The title-bar X hides NotPad to the tray (Windows and macOS only), keeping the quick-note chord alive.</summary>
    public bool KeepRunningInTray
    {
        get => _preferences.Current.KeepRunningInTray;
        set
        {
            if (value != KeepRunningInTray)
            {
                LastSave = SaveAsync(preferences => preferences.KeepRunningInTray = value, nameof(KeepRunningInTray));
            }
        }
    }

    /// <summary>Lines sent to a note start with the local date and time.</summary>
    public bool StampJots
    {
        get => _preferences.Current.StampJots;
        set
        {
            if (value != StampJots)
            {
                LastSave = SaveAsync(preferences => preferences.StampJots = value, nameof(StampJots));
            }
        }
    }

    /// <summary>The chord, when it works; otherwise why not, and the command-line way round it.</summary>
    /// <remarks>The Linux reasons already end with the desktop-shortcut advice, so it is added only when missing.</remarks>
    public string HotkeyStatus => HasHotkeyProblem
        ? WithShortcutHint(_hotkeys.Problem ?? UNAVAILABLE_TEXT)
        : $"Quick note shortcut: {AppConstants.SHORTCUT_QUICK_CAPTURE}";

    private static string WithShortcutHint(string reason) =>
        reason.Contains(AppConstants.QUICK_NOTE_COMMAND_LINE_HINT, StringComparison.Ordinal)
            ? reason
            : $"{reason} You can bind a desktop shortcut to \"{AppConstants.QUICK_NOTE_COMMAND_LINE_HINT}\".";

    public bool HasHotkeyProblem => !_hotkeys.IsQuickCaptureActive || _hotkeys.Problem != null;

    /// <summary>The save started by the last toggle, for tests.</summary>
    internal Task LastSave { get; private set; } = Task.CompletedTask;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _preferences.Changed -= OnPreferencesChanged;
        _hotkeys.StatusChanged -= OnHotkeyStatusChanged;
    }

    private async Task SaveAsync(Action<NotesPreferences> change, string setting)
    {
        await _preferences.UpdateAsync(change);
        _log.Info($"QuickNotesSettings - changed - Setting={setting}");
    }

    private void OnPreferencesChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(KeepRunningInTray));
        OnPropertyChanged(nameof(StampJots));
    }

    private void OnHotkeyStatusChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(HotkeyStatus));
        OnPropertyChanged(nameof(HasHotkeyProblem));
    }
}
