using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Spelling;

namespace NotPad.ViewModels;

/// <summary>The settings window's "Check spelling" switch and the dictionary's state.</summary>
/// <remarks>
/// <para>
/// <b>Not a <see cref="ViewModelBase"/>.</b> It has no command that could need an error dialog: a failed save is
/// logged and the switch still applies for this session, which is what the user asked for.
/// </para>
/// </remarks>
internal sealed partial class SpellingSettingsViewModel(SpellingPreferencesStore store, ISpellChecker checker, ILogSink log)
    : ObservableObject, IDisposable
{
    private const string READY_TEXT = "Ready";
    private const string LOADING_TEXT = "Loading dictionary…";
    private const string UNAVAILABLE_TEXT = "Spell check unavailable";

    private bool _loaded;
    private bool _loadFinished;
    private bool _subscribed;

    /// <summary>Raised on the UI thread after the user flips the switch (not by <see cref="LoadAsync"/>).</summary>
    public event EventHandler? EnabledChanged;

    [ObservableProperty]
    public partial bool IsEnabled { get; set; } = SpellingPreferences.Default.Enabled;

    public string StatusText => checker.IsReady ? READY_TEXT : _loadFinished ? UNAVAILABLE_TEXT : LOADING_TEXT;

    /// <summary>The save started by the last toggle, for tests.</summary>
    internal Task LastSave { get; private set; } = Task.CompletedTask;

    /// <summary>Reads the stored switch, then waits for the dictionary (its load never throws) to settle the status.</summary>
    public async Task LoadAsync()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            checker.Changed += OnCheckerChanged;
        }

        var preferences = await store.LoadAsync();
        _loaded = false;
        IsEnabled = preferences.Enabled;
        _loaded = true;

        OnPropertyChanged(nameof(StatusText));
        await checker.LoadAsync();
        _loadFinished = true;
        OnPropertyChanged(nameof(StatusText));
    }

    public void Dispose()
    {
        if (_subscribed)
        {
            checker.Changed -= OnCheckerChanged;
            _subscribed = false;
        }
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_loaded)
        {
            return;
        }

        EnabledChanged?.Invoke(this, EventArgs.Empty);
        LastSave = SaveAsync(value);
    }

    private async Task SaveAsync(bool enabled)
    {
        try
        {
            await store.SaveAsync(new SpellingPreferences(enabled));
        }
        catch (Exception exception) when (exception is DataStoreException or InvalidOperationException)
        {
            // A momentary store failure must not undo the visible switch; the next change carries it.
            log.Warn($"SpellingSettingsViewModel - switch not saved; it applies for this session only - Error={exception.GetType().Name}");
        }
    }

    /// <summary>Raised on the loader's thread.</summary>
    private void OnCheckerChanged(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(() => OnPropertyChanged(nameof(StatusText)));
}
