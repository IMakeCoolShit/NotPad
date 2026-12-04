using NotPad.Core.Sync;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The folder sync settings section over a fake sync service: refusals, Apply, Sync now and pass results.</summary>
public sealed class FolderSyncSettingsViewModelTests
{
    private readonly FakeSync _sync = new();
    private readonly ScriptedDialogs _dialogs = new();
    private readonly List<string> _sticky = [];

    [Fact]
    public Task Apply_InsideDataRoot_ShowsErrorAndDoesNotEnableAsync() => RunAsync(async settings =>
    {
        _sync.Refusal = new SyncConfigurationException(SyncProblem.FolderInsideDataRoot, "Choose a folder outside NotPad's data folder.");
        settings.FolderPath = "C:\\data\\inside";
        settings.IsEnabled = true;

        await settings.ApplyCommand.ExecuteAsync(null);

        Assert.Equal("Choose a folder outside NotPad's data folder.", settings.ErrorText);
        Assert.True(settings.HasError);
        Assert.False(settings.IsEnabled);
        Assert.False(_sync.Preferences.Enabled);
    });

    [Fact]
    public Task Apply_EnabledWithoutFolder_ShowsChooseFirstAsync() => RunAsync(async settings =>
    {
        settings.IsEnabled = true;

        await settings.ApplyCommand.ExecuteAsync(null);

        Assert.Equal("Choose a folder first.", settings.ErrorText);
        Assert.Equal(0, _sync.ConfigureCalls);
    });

    [Fact]
    public Task Apply_Accepted_SavesAndClearsTheErrorAsync() => RunAsync(async settings =>
    {
        settings.FolderPath = "D:\\Notes";
        settings.IsEnabled = true;
        settings.ErrorText = "old";

        await settings.ApplyCommand.ExecuteAsync(null);

        Assert.Null(settings.ErrorText);
        Assert.True(_sync.Preferences.Enabled);
        Assert.Equal("D:\\Notes", _sync.Preferences.FolderPath);
    });

    [Fact]
    public Task SyncNow_ShowsLastResultAsync() => RunAsync(async settings =>
    {
        _sync.NextReport = new FolderSyncReport(DateTime.UtcNow, 3, 1, 1, 0, 0, 0, 0, HasMore: false, SyncProblem.None, "D:\\Notes\\.notpad-conflicts\\a.md");

        await settings.SyncNowCommand.ExecuteAsync(null);

        Assert.StartsWith("Last sync ", settings.LastResultText, StringComparison.Ordinal);
        Assert.Contains("3 written, 1 imported, 1 conflict(s)", settings.LastResultText, StringComparison.Ordinal);
        Assert.Contains(".notpad-conflicts", settings.LastResultText, StringComparison.Ordinal);
        Assert.Empty(_sticky);
    });

    [Fact]
    public Task SyncNow_Failure_ShowsStickyAsync() => RunAsync(async settings =>
    {
        _sync.PassFailure = new IOException("disk gone");

        await settings.SyncNowCommand.ExecuteAsync(null);

        Assert.Single(_sticky);
        Assert.Equal(_sticky[0], settings.LastResultText);
    });

    [Fact]
    public Task SyncNow_UnexpectedFailure_ReachesTheGuardDialogAsync() => RunAsync(async settings =>
    {
        _sync.PassFailure = new ObjectDisposedException("sync");

        await settings.SyncNowCommand.ExecuteAsync(null);

        Assert.Single(_dialogs.Errors);
        Assert.Empty(_sticky);
    });

    [Fact]
    public Task DerivedFlags_FollowTheirTextsAsync() => RunAsync(settings =>
    {
        List<string?> raised = [];
        settings.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        settings.FolderPath = "D:\\Notes";
        settings.ErrorText = "bad";
        settings.LastResultText = "done";

        Assert.Contains(nameof(settings.HasFolder), raised);
        Assert.Contains(nameof(settings.HasError), raised);
        Assert.Contains(nameof(settings.HasLastResult), raised);
        Assert.True(settings.HasFolder && settings.HasError && settings.HasLastResult);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Browse_Cancelled_KeepsPathAsync() => RunAsync(async settings =>
    {
        settings.FolderPath = "D:\\Keep";
        _dialogs.FolderAnswer = null;

        await settings.BrowseCommand.ExecuteAsync(null);
        Assert.Equal("D:\\Keep", settings.FolderPath);

        _dialogs.FolderAnswer = "E:\\Chosen";
        await settings.BrowseCommand.ExecuteAsync(null);
        Assert.Equal("E:\\Chosen", settings.FolderPath);
    });

    [Fact]
    public Task PassCompleted_FromTheSyncThread_UpdatesLastResultAsync() => RunAsync(async settings =>
    {
        await Task.Run(() => _sync.Raise(new FolderSyncReport(DateTime.UtcNow, 0, 0, 0, 0, 0, 0, 0, HasMore: false, SyncProblem.FolderMissing, null)));

        await HeadlessShell.SettleUntilAsync(() => settings.LastResultText == "Sync folder not found. Sync is paused until it is back.");
    });

    private Task RunAsync(Func<FolderSyncSettingsViewModel, Task> body) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                using FolderSyncSettingsViewModel settings = new(_sync, _dialogs, _sticky.Add, NotPad.Core.NullLogSink.Instance);
                await settings.LoadAsync();
                await body(settings);
                return true;
            },
            CancellationToken.None);

    private sealed class FakeSync : IFolderSyncService
    {
        private SyncPreferences _saved = new();

        public event EventHandler<FolderSyncReport>? PassCompleted;

        public SyncPreferences Preferences => new() { Enabled = _saved.Enabled, FolderPath = _saved.FolderPath };

        public FolderSyncReport? LastReport { get; private set; }

        public Func<Guid, bool>? IsNoteBeingEdited { get; set; }

        public SyncConfigurationException? Refusal { get; set; }

        public Exception? PassFailure { get; set; }

        public FolderSyncReport NextReport { get; set; } = FolderSyncReport.Disabled(DateTime.UtcNow);

        public int ConfigureCalls { get; private set; }

        public void Raise(FolderSyncReport report) => PassCompleted?.Invoke(this, report);

        public Task<SyncProblem> ConfigureAsync(SyncPreferences preferences, CancellationToken cancellationToken = default)
        {
            ConfigureCalls++;
            if (Refusal != null)
            {
                throw Refusal;
            }

            _saved = new() { Enabled = preferences.Enabled, FolderPath = preferences.FolderPath };
            return Task.FromResult(SyncProblem.None);
        }

        public Task LoadAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Start()
        {
        }

        public void RequestPass()
        {
        }

        public Task<FolderSyncReport> RunPassNowAsync(CancellationToken cancellationToken = default)
        {
            if (PassFailure != null)
            {
                throw PassFailure;
            }

            LastReport = NextReport;
            return Task.FromResult(NextReport);
        }

        public Task<Guid?> FindMappedNoteAsync(string fullPath, CancellationToken cancellationToken = default) =>
            Task.FromResult<Guid?>(null);

        public Task StopAsync() => Task.CompletedTask;
    }
}