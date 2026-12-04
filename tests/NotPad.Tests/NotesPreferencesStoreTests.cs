using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Models;
using NotPad.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>The one writer of the notes preferences: old JSON keeps the new defaults, updates persist and stay bounded.</summary>
public sealed class NotesPreferencesStoreTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly AppMetaRepository _appMeta;
    private readonly NotesPreferencesStore _store;

    public NotesPreferencesStoreTests()
    {
        _appMeta = new AppMetaRepository(_environment.ConnectionFactory);
        _store = new NotesPreferencesStore(_appMeta, _environment.Log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _store.Dispose();
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task OldJsonWithOnlyTheTarget_KeepsTheNewDefaultsAsync()
    {
        await _appMeta.SetAsync(AppConstants.META_KEY_NOTES_PREFERENCES, "{\"captureTarget\":1}", CancellationToken.None);

        await _store.LoadAsync(CancellationToken.None);

        Assert.Equal(QuickCaptureTarget.CurrentNote, _store.Current.CaptureTarget);
        Assert.True(_store.Current.KeepRunningInTray);
        Assert.False(_store.Current.StampJots);
        Assert.False(_store.Current.TrayNoticeShown);
        Assert.Empty(_store.Current.RecentTargets);
        Assert.Empty(_store.Current.BoxPlacements);
    }

    [Fact]
    public async Task Update_PersistsAndRaisesChangedAsync()
    {
        await _store.LoadAsync(CancellationToken.None);
        var noteId = Guid.NewGuid();
        var changes = 0;
        _store.Changed += (_, _) => changes++;

        await _store.UpdateAsync(
            preferences =>
            {
                preferences.CaptureTarget = QuickCaptureTarget.Note;
                preferences.TargetNoteId = noteId;
                preferences.StampJots = true;
            },
            CancellationToken.None);

        Assert.Equal(1, changes);
        var stored = await _appMeta.GetJsonAsync<NotesPreferences>(AppConstants.META_KEY_NOTES_PREFERENCES, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal(QuickCaptureTarget.Note, stored.CaptureTarget);
        Assert.Equal(noteId, stored.TargetNoteId);
        Assert.True(stored.StampJots);
        Assert.True(stored.KeepRunningInTray);
    }

    [Fact]
    public async Task Update_TrimsRecentsAndPlacementsToTheirCapsAsync()
    {
        await _store.LoadAsync(CancellationToken.None);

        await _store.UpdateAsync(
            preferences =>
            {
                for (var i = 0; i < 20; i++)
                {
                    preferences.RecentTargets.Add(new RecentTarget { NoteId = Guid.NewGuid(), Title = $"note {i}" });
                    preferences.BoxPlacements.Add(new BoxPlacement { ScreenKey = $"screen {i}", X = i, Y = i, Width = 400 });
                }
            },
            CancellationToken.None);

        Assert.Equal(AppConstants.QUICK_CAPTURE_MAX_RECENT_TARGETS, _store.Current.RecentTargets.Count);
        Assert.Equal(AppConstants.MAX_QUICK_CAPTURE_PLACEMENTS, _store.Current.BoxPlacements.Count);
        Assert.Equal("note 0", _store.Current.RecentTargets[0].Title);
        var stored = await _appMeta.GetJsonAsync<NotesPreferences>(AppConstants.META_KEY_NOTES_PREFERENCES, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Equal(AppConstants.MAX_QUICK_CAPTURE_PLACEMENTS, stored.BoxPlacements.Count);
    }

    [Fact]
    public async Task Update_AfterAFailedLoad_DoesNotSaveTheDefaultsOverTheStoredPreferencesAsync()
    {
        await _appMeta.SetAsync(AppConstants.META_KEY_NOTES_PREFERENCES, "{\"stampJots\":true,\"keepRunningInTray\":false}", CancellationToken.None);
        FlakyAppMeta flaky = new(_appMeta) { FailReads = true };
        using NotesPreferencesStore store = new(flaky, _environment.Log);

        await store.LoadAsync(CancellationToken.None);
        await store.UpdateAsync(preferences => preferences.TrayNoticeShown = true, CancellationToken.None);

        var stored = await _appMeta.GetJsonAsync<NotesPreferences>(AppConstants.META_KEY_NOTES_PREFERENCES, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.True(stored.StampJots);
        Assert.False(stored.KeepRunningInTray);
        Assert.False(stored.TrayNoticeShown);
    }

    [Fact]
    public async Task Update_AfterAFailedLoad_ReadsAgainThenSavesOnTopOfTheStoredPreferencesAsync()
    {
        await _appMeta.SetAsync(AppConstants.META_KEY_NOTES_PREFERENCES, "{\"stampJots\":true,\"keepRunningInTray\":false}", CancellationToken.None);
        FlakyAppMeta flaky = new(_appMeta) { FailReads = true };
        using NotesPreferencesStore store = new(flaky, _environment.Log);
        await store.LoadAsync(CancellationToken.None);

        flaky.FailReads = false;
        await store.UpdateAsync(preferences => preferences.TrayNoticeShown = true, CancellationToken.None);

        var stored = await _appMeta.GetJsonAsync<NotesPreferences>(AppConstants.META_KEY_NOTES_PREFERENCES, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.True(stored.StampJots);
        Assert.False(stored.KeepRunningInTray);
        Assert.True(stored.TrayNoticeShown);
    }

    [Fact]
    public async Task Load_AfterChangesMadeWhileUnread_KeepsThemOnTopOfTheStoredPreferencesAsync()
    {
        await _appMeta.SetAsync(AppConstants.META_KEY_NOTES_PREFERENCES, "{\"stampJots\":true,\"keepRunningInTray\":false}", CancellationToken.None);
        FlakyAppMeta flaky = new(_appMeta) { FailReads = true };
        using NotesPreferencesStore store = new(flaky, _environment.Log);
        await store.LoadAsync(CancellationToken.None);
        await store.UpdateAsync(preferences => preferences.TrayNoticeShown = true, CancellationToken.None);

        flaky.FailReads = false;
        await store.LoadAsync(CancellationToken.None);

        Assert.True(store.Current.TrayNoticeShown);
        Assert.True(store.Current.StampJots);
        var stored = await _appMeta.GetJsonAsync<NotesPreferences>(AppConstants.META_KEY_NOTES_PREFERENCES, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.True(stored.StampJots);
        Assert.False(stored.KeepRunningInTray);
        Assert.True(stored.TrayNoticeShown);
    }

    /// <summary>The real store, with reads that fail as a locked database does while <see cref="FailReads"/> is set.</summary>
    private sealed class FlakyAppMeta(IAppMetaRepository inner) : IAppMetaRepository
    {
        public bool FailReads { get; set; }

        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            FailReads ? throw Locked() : inner.GetAsync(key, cancellationToken);

        public Task SetAsync(string key, string? value, CancellationToken cancellationToken = default) =>
            inner.SetAsync(key, value, cancellationToken);

        public Task<T?> GetJsonAsync<T>(string key, CancellationToken cancellationToken = default) where T : class =>
            FailReads ? throw Locked() : inner.GetJsonAsync<T>(key, cancellationToken);

        public Task SetJsonAsync<T>(string key, T value, CancellationToken cancellationToken = default) where T : class =>
            inner.SetJsonAsync(key, value, cancellationToken);

        private static DataStoreException Locked() => new(DataStoreFailure.Locked, "database is locked (simulated)");
    }
}
