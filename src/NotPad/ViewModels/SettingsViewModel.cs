using Avalonia.Styling;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>
/// The settings window: light/dark, capture-to-clipboard, spell check, folder sync and quick notes. Deliberately small:
/// the product keeps configuration to the few things worth remembering, not a wall of options.
/// </summary>
internal sealed partial class SettingsViewModel(
    ThemeController theme,
    CaptureOptionsViewModel capture,
    SpellingSettingsViewModel spelling,
    FolderSyncSettingsViewModel sync,
    QuickNotesSettingsViewModel quickNotes,
    EditorColorSettingsViewModel editorColor,
    IDialogService dialogs,
    ILogSink log) : ViewModelBase(dialogs, log)
{
    /// <summary>True when the app is in night (dark) mode; drives the day/night toggle.</summary>
    public bool IsDarkMode => theme.Current == ThemeVariant.Dark;

    /// <summary>The capture options, for the "auto-add captures to clipboard" toggle.</summary>
    public CaptureOptionsViewModel Capture { get; } = capture;

    /// <summary>The global "Check spelling" switch.</summary>
    public SpellingSettingsViewModel Spelling { get; } = spelling;

    /// <summary>The folder sync section.</summary>
    public FolderSyncSettingsViewModel Sync { get; } = sync;

    /// <summary>The quick notes section: tray, jot time stamp, and the chord's status.</summary>
    public QuickNotesSettingsViewModel QuickNotes { get; } = quickNotes;

    /// <summary>The main window, for the editor font size (the same setting as View &gt; Zoom).</summary>
    public MainWindowViewModel? Shell { get; init; }

    /// <summary>The editor background colour.</summary>
    public EditorColorSettingsViewModel EditorColor { get; } = editorColor;

    [RelayCommand]
    private Task UseDarkAsync() => SetThemeAsync(ThemeVariant.Dark);

    [RelayCommand]
    private Task UseLightAsync() => SetThemeAsync(ThemeVariant.Light);

    private Task SetThemeAsync(ThemeVariant variant) => ExecuteGuardedAsync(
        async () =>
        {
            await theme.SetAsync(variant);
            OnPropertyChanged(nameof(IsDarkMode));
        },
        nameof(SetThemeAsync));
}
