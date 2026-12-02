using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Sync;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The settings window's "Folder sync" section: folder, switch, Apply, Sync now and the last result.</summary>
/// <remarks>
/// <para>
/// <b>Nothing changes until Apply.</b> Browsing and ticking only edit this view model; Apply hands both to
/// <see cref="IFolderSyncService.ConfigureAsync"/>, which validates the folder and saves nothing when it refuses one.
/// A refusal is shown in <see cref="ErrorText"/> and the switch goes back to what is saved.
/// </para>
/// <para>
/// <b>Conflict notices are the shell's job.</b> The main window shows the sticky message for every pass with
/// conflicts; this section keeps the latest result, conflict copy included, in <see cref="LastResultText"/>, and
/// uses <c>showSticky</c> only when a "Sync now" the user asked for fails outright.
/// </para>
/// </remarks>
internal sealed partial class FolderSyncSettingsViewModel(
    IFolderSyncService sync,
    IDialogService dialogs,
    Action<string> showSticky,
    ILogSink log) : ViewModelBase(dialogs, log), IDisposable
{
    private const string BROWSE_TITLE = "Choose a folder to mirror your notes into";
    private const string CHOOSE_FIRST_TEXT = "Choose a folder first.";
    private const string SAVED_ON_TEXT = "Folder sync is on.";
    private const string SAVED_OFF_TEXT = "Folder sync is off.";
    private const string SYNC_FAILED_FORMAT = "Folder sync failed: {0}";
    private const string TIME_FORMAT = "HH:mm";
    private const string RESULT_FORMAT = "Last sync {0}: {1} written, {2} imported, {3} conflict(s)";
    private const string RESULT_EXTRA_FORMAT = ", {0} {1}";
    private const string SKIPPED_WORD = "skipped";
    private const string ERRORS_WORD = "error(s)";
    private const string CONFLICT_COPY_FORMAT = " (copy in {0})";
    private const string RESULT_DISABLED = "Folder sync is off.";
    private const string RESULT_FOLDER_MISSING = "Sync folder not found. Sync is paused until it is back.";
    private const string RESULT_NOT_WRITABLE = "NotPad cannot write to the sync folder.";
    private const string RESULT_INSIDE_DATA = "The sync folder must be outside NotPad's data folder.";

    private bool _subscribed;

    [ObservableProperty]
    public partial bool IsEnabled { get; set; }

    [ObservableProperty]
    public partial string? FolderPath { get; set; }

    [ObservableProperty]
    public partial string? ErrorText { get; set; }

    [ObservableProperty]
    public partial string? LastResultText { get; set; }

    public bool HasFolder => !string.IsNullOrWhiteSpace(FolderPath);

    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    public bool HasLastResult => !string.IsNullOrEmpty(LastResultText);

    /// <summary>Shows what is saved and the last pass. Call on the UI thread, at start and whenever the window opens.</summary>
    public Task LoadAsync()
    {
        if (!_subscribed)
        {
            _subscribed = true;
            sync.PassCompleted += OnPassCompleted;
        }

        var saved = sync.Preferences;
        IsEnabled = saved.Enabled;
        FolderPath = saved.FolderPath;
        ErrorText = null;
        if (sync.LastReport is { } report)
        {
            LastResultText = DescribeReport(report);
        }

        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_subscribed)
        {
            sync.PassCompleted -= OnPassCompleted;
            _subscribed = false;
        }
    }

    /// <summary>The one-line summary of a pass shown under the section.</summary>
    internal static string DescribeReport(FolderSyncReport report)
    {
        switch (report.Problem)
        {
            case SyncProblem.Disabled:
                return RESULT_DISABLED;
            case SyncProblem.FolderMissing:
                return RESULT_FOLDER_MISSING;
            case SyncProblem.FolderNotWritable:
                return RESULT_NOT_WRITABLE;
            case SyncProblem.FolderInsideDataRoot:
                return RESULT_INSIDE_DATA;
            default:
                break;
        }

        var culture = CultureInfo.CurrentCulture;
        var text = string.Format(
            culture,
            RESULT_FORMAT,
            report.FinishedUtc.ToLocalTime().ToString(TIME_FORMAT, culture),
            report.Written,
            report.Imported,
            report.Conflicts);

        if (report.Skipped > 0)
        {
            text += string.Format(culture, RESULT_EXTRA_FORMAT, report.Skipped, SKIPPED_WORD);
        }

        if (report.Errors > 0)
        {
            text += string.Format(culture, RESULT_EXTRA_FORMAT, report.Errors, ERRORS_WORD);
        }

        if (report.Conflicts > 0 && report.LastConflictPath != null)
        {
            text += string.Format(culture, CONFLICT_COPY_FORMAT, report.LastConflictPath);
        }

        return text;
    }

    [RelayCommand]
    private Task BrowseAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var chosen = await Dialogs.OpenFolderAsync(BROWSE_TITLE);
            if (string.IsNullOrWhiteSpace(chosen))
            {
                return;   // cancelled: the path stays as it was
            }

            FolderPath = chosen;
            ErrorText = null;
        },
        nameof(BrowseAsync));

    [RelayCommand]
    private Task ApplyAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (IsEnabled && !HasFolder)
            {
                ErrorText = CHOOSE_FIRST_TEXT;
                return;
            }

            try
            {
                await sync.ConfigureAsync(new SyncPreferences { Enabled = IsEnabled, FolderPath = FolderPath });
            }
            catch (SyncConfigurationException exception)
            {
                Log.Info($"FolderSyncSettingsViewModel - folder refused - Problem={exception.Problem}");
                ErrorText = exception.Message;
                IsEnabled = sync.Preferences.Enabled;
                return;
            }

            var saved = sync.Preferences;
            IsEnabled = saved.Enabled;
            FolderPath = saved.FolderPath;
            ErrorText = null;
            LastResultText ??= saved.Enabled ? SAVED_ON_TEXT : SAVED_OFF_TEXT;
        },
        nameof(ApplyAsync));

    /// <remarks>The pass runs on the thread pool (the service moves it there); only the result lands back here.</remarks>
    [RelayCommand]
    private Task SyncNowAsync() => ExecuteGuardedAsync(
        async () =>
        {
            try
            {
                var report = await sync.RunPassNowAsync();
                LastResultText = DescribeReport(report);
            }
            catch (Exception exception) when (exception is DataStoreException or IOException or UnauthorizedAccessException)
            {
                // The expected failures get the friendly sticky; anything else reaches the guard's log-and-dialog boundary.
                Log.Error($"FolderSyncSettingsViewModel - sync now failed - Error={exception.GetType().Name}", exception);
                var message = string.Format(CultureInfo.CurrentCulture, SYNC_FAILED_FORMAT, Describe(exception));
                LastResultText = message;
                showSticky(message);
            }
        },
        nameof(SyncNowAsync));

    partial void OnFolderPathChanged(string? value) => OnPropertyChanged(nameof(HasFolder));

    partial void OnErrorTextChanged(string? value) => OnPropertyChanged(nameof(HasError));

    partial void OnLastResultTextChanged(string? value) => OnPropertyChanged(nameof(HasLastResult));

    /// <summary>Raised on the sync thread.</summary>
    private void OnPassCompleted(object? sender, FolderSyncReport report) =>
        Dispatcher.UIThread.Post(() => LastResultText = DescribeReport(report));
}
