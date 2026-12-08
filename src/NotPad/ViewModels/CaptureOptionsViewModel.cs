using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Data;
using NotPad.Core.Recording;
using NotPad.Core.Services;
using NotPad.Models;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>How much the recorder trades size for smoothness.</summary>
internal enum CaptureQuality
{
    /// <summary>Four frames a second. Smallest files; fine for a slow, deliberate repro.</summary>
    Low,

    /// <summary>Eight frames a second. The default, and the right answer for bug triage.</summary>
    Normal,

    /// <summary>Fifteen frames a second. For animation and scrolling glitches, at real cost.</summary>
    High
}

/// <summary>Backs the Capture menu, which is the entire settings surface of the application.</summary>
/// <remarks>
/// <para>
/// These choices live inline in the Capture menu, one click from the action they affect, rather than in a
/// preferences dialog.
/// </para>
/// <para>
/// The selected display is persisted by its platform id, never by its index in the list. A
/// monitor unplugged between sessions must make the app fall back to the whole virtual screen,
/// not silently start recording a different monitor.
/// </para>
/// </remarks>
internal sealed partial class CaptureOptionsViewModel(
    ICaptureService capture,
    IAppMetaRepository appMeta,
    IDialogService dialogs,
    ILogSink log) : ViewModelBase(dialogs, log)
{
    /// <summary>The sentinel a menu item passes to mean "the whole virtual screen".</summary>
    internal const string ALL_DISPLAYS_ID = "";

    /// <summary>The largest value the Delay submenu offers.</summary>
    /// <remarks>Must not exceed <see cref="AppConstants.MAX_CAPTURE_DELAY_SECONDS"/>, the hard limit <c>CaptureService</c> clamps to.</remarks>
    private const int MAX_MENU_DELAY_SECONDS = 5;

    /// <summary>Label for the entry that captures the whole virtual screen.</summary>
    internal const string ALL_DISPLAYS_NAME = "All displays";

    /// <summary>"All displays" first, then one entry per monitor. Built for the Display submenu.</summary>
    public ObservableCollection<MenuChoiceViewModel> Displays { get; } = [];

    [ObservableProperty]
    public partial string? SelectedDisplayId { get; set; }

    [ObservableProperty]
    public partial int DelaySeconds { get; set; }

    [ObservableProperty]
    public partial bool HideMainWindow { get; set; } = true;

    /// <summary>Capture the default microphone into recordings. Off until the user says so.</summary>
    [ObservableProperty]
    public partial bool RecordMicrophone { get; set; }

    /// <summary>Capture what the computer is playing into recordings. Off until the user says so.</summary>
    [ObservableProperty]
    public partial bool RecordSystemAudio { get; set; }

    /// <summary>Record only NotPad's own window, drawn by the app itself, never the screen. Off until the user says so.</summary>
    [ObservableProperty]
    public partial bool RecordAppWindowOnly { get; set; }

    /// <summary>Label for the entry that uses whichever microphone is found first.</summary>
    internal const string DEFAULT_MICROPHONE_NAME = "Default microphone";

    /// <summary>"Default microphone" first, then every device ffmpeg lists. Filled by <see cref="RefreshMicrophonesAsync"/>.</summary>
    public ObservableCollection<string> Microphones { get; } = [DEFAULT_MICROPHONE_NAME];

    /// <summary>The chosen microphone's name, or <see cref="DEFAULT_MICROPHONE_NAME"/>.</summary>
    [ObservableProperty]
    public partial string SelectedMicrophone { get; set; } = DEFAULT_MICROPHONE_NAME;

    /// <summary>The selected display entry, for the Settings screen picker.</summary>
    public MenuChoiceViewModel? SelectedDisplayChoice
    {
        get => Displays.FirstOrDefault(display => display.IsChecked);
        set
        {
            if (value != null && !value.IsChecked)
            {
                SetDisplayCommand.Execute(value.Parameter);
            }
        }
    }

    [ObservableProperty]
    public partial CaptureQuality Quality { get; set; } = CaptureQuality.Normal;

    [ObservableProperty]
    public partial bool IsSupported { get; set; } = true;

    [ObservableProperty]
    public partial string? UnsupportedReason { get; set; }

    /// <summary>Shown once per install when running on XWayland, then dismissed forever.</summary>
    [ObservableProperty]
    public partial bool ShowXWaylandBanner { get; set; }

    /// <summary>The recording frame rate: 30, 45 or 60, chosen in the Capture menu.</summary>
    [ObservableProperty]
    public partial int FramesPerSecond { get; set; } = RecordingFormat.FPS_30;

    /// <summary>Whether a completed capture is auto-copied to the clipboard.</summary>
    [ObservableProperty]
    public partial bool AutoAddCapturesToClipboard { get; set; }

    /// <summary>Whether the one-time auto-clipboard prompt has been answered.</summary>
    public bool ClipboardPromptShown { get; private set; }

    /// <summary>The selected display's name, for the status hint.</summary>
    public string SelectedDisplayName
    {
        get
        {
            foreach (var display in Displays)
            {
                if (string.Equals(display.Parameter, SelectedDisplayId ?? ALL_DISPLAYS_ID, StringComparison.Ordinal))
                {
                    return display.Label;
                }
            }

            return ALL_DISPLAYS_NAME;
        }
    }

    /// <summary>Reads the stored preferences and asks the platform what it can actually do.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var preferences = await appMeta.GetJsonAsync<CapturePreferences>(
            AppConstants.META_KEY_CAPTURE_OPTIONS, cancellationToken) ?? new();

        DelaySeconds = Math.Clamp(preferences.DelaySeconds, 0, MAX_MENU_DELAY_SECONDS);
        HideMainWindow = preferences.HideMainWindow;
        RecordMicrophone = preferences.RecordMicrophone;
        RecordSystemAudio = preferences.RecordSystemAudio;
        RecordAppWindowOnly = preferences.RecordAppWindowOnly;
        _loadingMicrophone = true;
        if (!string.IsNullOrEmpty(preferences.MicrophoneDevice))
        {
            if (!Microphones.Contains(preferences.MicrophoneDevice))
            {
                Microphones.Add(preferences.MicrophoneDevice);
            }

            SelectedMicrophone = preferences.MicrophoneDevice;
        }

        _loadingMicrophone = false;
        Quality = Enum.IsDefined(preferences.Quality) ? preferences.Quality : CaptureQuality.Normal;
        FramesPerSecond = preferences.FramesPerSecond is RecordingFormat.FPS_30 or RecordingFormat.FPS_45 or RecordingFormat.FPS_60
            ? preferences.FramesPerSecond
            : RecordingFormat.FPS_30;
        AutoAddCapturesToClipboard = preferences.AutoAddCapturesToClipboard;
        ClipboardPromptShown = preferences.ClipboardPromptShown;

        var support = await capture.GetSupportAsync(cancellationToken);
        IsSupported = support.IsSupported;
        UnsupportedReason = support.Reason;

        await RefreshDisplaysAsync(preferences.DisplayId, cancellationToken);
        await LoadXWaylandBannerAsync(support, cancellationToken);
    }

    /// <summary>The capture request for a screenshot, exactly as the menu currently stands.</summary>
    public CaptureRequest BuildRequest() => new()
    {
        DisplayId = SelectedDisplayId,
        DelaySeconds = DelaySeconds,
        HideMainWindow = HideMainWindow
    };

    /// <summary>The recording options for a new session, exactly as the menu currently stands.</summary>
    public RecordingOptions BuildRecordingOptions() => new()
    {
        FramesPerSecond = FramesPerSecond,
        DisplayId = SelectedDisplayId,
        RecordMicrophone = RecordMicrophone,
        MicrophoneDevice = ChosenMicrophoneDevice,
        RecordSystemAudio = RecordSystemAudio
    };

    private bool _loadingMicrophone;

    /// <summary>The newest save; each save waits for it, so the latest choices are always the last written.</summary>
    /// <remarks>Only touched on the UI thread, so no lock.</remarks>
    private Task _lastPersist = Task.CompletedTask;

    internal string? ChosenMicrophoneDevice =>
        string.Equals(SelectedMicrophone, DEFAULT_MICROPHONE_NAME, StringComparison.Ordinal) ? null : SelectedMicrophone;

    /// <summary>Lists the microphones again (Settings opens it); keeps the chosen one even when it is unplugged.</summary>
    public async Task RefreshMicrophonesAsync(CancellationToken cancellationToken = default)
    {
        var devices = await capture.GetMicrophonesAsync(cancellationToken);
        var chosen = SelectedMicrophone;
        _loadingMicrophone = true;
        Microphones.Clear();
        Microphones.Add(DEFAULT_MICROPHONE_NAME);
        foreach (var device in devices)
        {
            Microphones.Add(device);
        }

        if (!Microphones.Contains(chosen))
        {
            Microphones.Add(chosen);
        }

        SelectedMicrophone = chosen;
        _loadingMicrophone = false;
    }

    partial void OnSelectedMicrophoneChanged(string value)
    {
        if (_loadingMicrophone || value == null)
        {
            return;
        }

        _ = ExecuteGuardedAsync(() => PersistAsync(CancellationToken.None), nameof(OnSelectedMicrophoneChanged));
    }

    [RelayCommand]
    private Task ToggleAutoClipboardAsync() => ExecuteGuardedAsync(
        async () =>
        {
            AutoAddCapturesToClipboard = !AutoAddCapturesToClipboard;
            ClipboardPromptShown = true;   // an explicit choice also counts as answered
            await PersistAsync(CancellationToken.None);
        },
        nameof(ToggleAutoClipboardAsync));

    /// <summary>Records the answer to the one-time "auto-copy captures?" prompt and persists it.</summary>
    public async Task SetClipboardPromptResultAsync(bool autoCopy)
    {
        AutoAddCapturesToClipboard = autoCopy;
        ClipboardPromptShown = true;
        await PersistAsync(CancellationToken.None);
    }

    [RelayCommand]
    private Task SetFrameRateAsync(string? framesPerSecond) => ExecuteGuardedAsync(
        async () =>
        {
            FramesPerSecond = int.TryParse(framesPerSecond, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
                && parsed is RecordingFormat.FPS_30 or RecordingFormat.FPS_45 or RecordingFormat.FPS_60
                ? parsed
                : RecordingFormat.FPS_30;

            await PersistAsync(CancellationToken.None);
        },
        nameof(SetFrameRateAsync));

    partial void OnSelectedDisplayIdChanged(string? value)
    {
        UpdateDisplayChecks();
        OnPropertyChanged(nameof(SelectedDisplayName));
        OnPropertyChanged(nameof(SelectedDisplayChoice));
    }

    [RelayCommand]
    private Task SetDisplayAsync(string? displayId) => ExecuteGuardedAsync(
        async () =>
        {
            SelectedDisplayId = string.IsNullOrEmpty(displayId) ? null : displayId;
            await PersistAsync(CancellationToken.None);
        },
        nameof(SetDisplayAsync));

    [RelayCommand]
    private Task SetDelayAsync(string? seconds) => ExecuteGuardedAsync(
        async () =>
        {
            DelaySeconds = int.TryParse(seconds, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? Math.Clamp(parsed, 0, MAX_MENU_DELAY_SECONDS)
                : 0;

            await PersistAsync(CancellationToken.None);
        },
        nameof(SetDelayAsync));

    [RelayCommand]
    private Task SetQualityAsync(string? quality) => ExecuteGuardedAsync(
        async () =>
        {
            Quality = Enum.TryParse<CaptureQuality>(quality, ignoreCase: true, out var parsed)
                ? parsed
                : CaptureQuality.Normal;

            await PersistAsync(CancellationToken.None);
        },
        nameof(SetQualityAsync));

    [RelayCommand]
    private Task ToggleSystemAudioAsync() => ExecuteGuardedAsync(
        async () =>
        {
            RecordSystemAudio = !RecordSystemAudio;
            await PersistAsync(CancellationToken.None);
        },
        nameof(ToggleSystemAudioAsync));

    [RelayCommand]
    private Task ToggleAppWindowOnlyAsync() => ExecuteGuardedAsync(
        async () =>
        {
            RecordAppWindowOnly = !RecordAppWindowOnly;
            await PersistAsync(CancellationToken.None);
        },
        nameof(ToggleAppWindowOnlyAsync));

    [RelayCommand]
    private Task ToggleMicrophoneAsync() => ExecuteGuardedAsync(
        async () =>
        {
            RecordMicrophone = !RecordMicrophone;
            await PersistAsync(CancellationToken.None);
        },
        nameof(ToggleMicrophoneAsync));

    [RelayCommand]
    private Task ToggleHideWindowAsync() => ExecuteGuardedAsync(
        async () =>
        {
            HideMainWindow = !HideMainWindow;
            await PersistAsync(CancellationToken.None);
        },
        nameof(ToggleHideWindowAsync));

    [RelayCommand]
    private Task DismissXWaylandBannerAsync() => ExecuteGuardedAsync(
        async () =>
        {
            ShowXWaylandBanner = false;
            await appMeta.SetAsync(
                AppConstants.META_KEY_XWAYLAND_BANNER_DISMISSED,
                bool.TrueString,
                CancellationToken.None);
        },
        nameof(DismissXWaylandBannerAsync));

    private async Task RefreshDisplaysAsync(string? storedDisplayId, CancellationToken cancellationToken)
    {
        Displays.Clear();
        Displays.Add(new MenuChoiceViewModel(ALL_DISPLAYS_NAME, ALL_DISPLAYS_ID, SetDisplayCommand));

        var displays = await capture.GetDisplaysAsync(cancellationToken);
        foreach (var display in displays)
        {
            Displays.Add(new MenuChoiceViewModel(BuildDisplayName(display), display.Id, SetDisplayCommand));
        }

        // A monitor that is no longer attached must not silently become a different monitor, so an
        // id that is not in the current list falls back to the whole virtual screen.
        var matched = false;
        if (!string.IsNullOrEmpty(storedDisplayId))
        {
            foreach (var display in displays)
            {
                if (string.Equals(display.Id, storedDisplayId, StringComparison.Ordinal))
                {
                    matched = true;
                    break;
                }
            }
        }

        SelectedDisplayId = matched ? storedDisplayId : null;
        UpdateDisplayChecks();
        OnPropertyChanged(nameof(SelectedDisplayName));
        OnPropertyChanged(nameof(SelectedDisplayChoice));
    }

    /// <summary>Moves the tick to the selected monitor. Cheap: this list is never more than a handful.</summary>
    private void UpdateDisplayChecks()
    {
        var selected = SelectedDisplayId ?? ALL_DISPLAYS_ID;
        foreach (var display in Displays)
        {
            display.IsChecked = string.Equals(display.Parameter, selected, StringComparison.Ordinal);
        }
    }

    private async Task LoadXWaylandBannerAsync(CaptureSupport support, CancellationToken cancellationToken)
    {
        if (!support.IsLikelyXWayland)
        {
            ShowXWaylandBanner = false;
            return;
        }

        var dismissed = await appMeta.GetAsync(AppConstants.META_KEY_XWAYLAND_BANNER_DISMISSED, cancellationToken);
        ShowXWaylandBanner = !string.Equals(dismissed, bool.TrueString, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Saves the current choices after every earlier save; separate writes could otherwise commit out of order.</summary>
    private Task PersistAsync(CancellationToken cancellationToken)
    {
        // Taken now, not after the wait: this call's choices are the ones it must write.
        CapturePreferences snapshot = new()
        {
            DisplayId = SelectedDisplayId,
            DelaySeconds = DelaySeconds,
            HideMainWindow = HideMainWindow,
            Quality = Quality,
            FramesPerSecond = FramesPerSecond,
            RecordMicrophone = RecordMicrophone,
            MicrophoneDevice = ChosenMicrophoneDevice,
            RecordSystemAudio = RecordSystemAudio,
            RecordAppWindowOnly = RecordAppWindowOnly,
            AutoAddCapturesToClipboard = AutoAddCapturesToClipboard,
            ClipboardPromptShown = ClipboardPromptShown
        };

        _lastPersist = PersistAfterAsync(_lastPersist, snapshot, cancellationToken);
        return _lastPersist;
    }

    private async Task PersistAfterAsync(Task previous, CapturePreferences snapshot, CancellationToken cancellationToken)
    {
        // The earlier save's failure is reported by its own caller; it must not stop this one.
        await previous.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        await appMeta.SetJsonAsync(AppConstants.META_KEY_CAPTURE_OPTIONS, snapshot, cancellationToken);
    }

    private static string BuildDisplayName(CaptureDisplay display)
    {
        var suffix = display.IsPrimary ? " (primary)" : string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{display.Name} - {display.Bounds.Width}x{display.Bounds.Height}{suffix}");
    }
}
