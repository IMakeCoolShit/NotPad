using NotPad.Core.Data;
using NotPad.Core.Spelling;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The settings window's spell-check switch: persisted, announced, and the dictionary's state shown.</summary>
public sealed class SpellingSettingsViewModelTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly SpellingPreferencesStore _store;
    private readonly FakeChecker _checker = new();

    public SpellingSettingsViewModelTests()
    {
        _store = new SpellingPreferencesStore(new AppMetaRepository(_environment.ConnectionFactory), _environment.Log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public Task Toggle_PersistsAndRaisesEnabledChangedAsync() => RunOnUiAsync(async () =>
    {
        _checker.Complete(ready: true);
        using SpellingSettingsViewModel spelling = new(_store, _checker, _environment.Log);
        var changes = 0;
        spelling.EnabledChanged += (_, _) => changes++;

        await spelling.LoadAsync();
        Assert.True(spelling.IsEnabled);
        Assert.Equal(0, changes);

        spelling.IsEnabled = false;
        await spelling.LastSave;

        Assert.Equal(1, changes);
        Assert.False((await _store.LoadAsync(CancellationToken.None)).Enabled);
    });

    [Fact]
    public Task StatusText_FollowsCheckerReadyAsync() => RunOnUiAsync(async () =>
    {
        using SpellingSettingsViewModel spelling = new(_store, _checker, _environment.Log);
        var load = spelling.LoadAsync();
        await HeadlessShell.PumpAsync(50);
        Assert.Equal("Loading dictionary…", spelling.StatusText);

        _checker.Complete(ready: true);
        await load;
        await HeadlessShell.SettleUntilAsync(() => spelling.StatusText == "Ready");

        _checker.IsReadyValue = false;
        _checker.RaiseChanged();
        await HeadlessShell.SettleUntilAsync(() => spelling.StatusText == "Spell check unavailable");
    });

    private static Task RunOnUiAsync(Func<Task> body) =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                await body();
                return true;
            },
            CancellationToken.None);

    private sealed class FakeChecker : ISpellChecker
    {
        private readonly TaskCompletionSource _load = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler? Changed;

        public bool IsReadyValue { get; set; }

        public bool IsReady => IsReadyValue;

        public void Complete(bool ready)
        {
            IsReadyValue = ready;
            _load.TrySetResult();
            RaiseChanged();
        }

        public void RaiseChanged() => Task.Run(() => Changed?.Invoke(this, EventArgs.Empty)).Wait();

        public bool IsCorrect(ReadOnlySpan<char> word) => true;

        public Task<IReadOnlyList<string>> SuggestAsync(string word, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>([]);

        public Task<bool> AddToUserDictionaryAsync(string word, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task LoadAsync(CancellationToken cancellationToken = default) => _load.Task;
    }
}