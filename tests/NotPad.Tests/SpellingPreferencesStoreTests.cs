using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Spelling;
using Xunit;

namespace NotPad.Tests;

/// <summary>The global spell-check switch survives a restart and a corrupt row reads as the default.</summary>
public sealed class SpellingPreferencesStoreTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly AppMetaRepository _appMeta;
    private readonly SpellingPreferencesStore _store;

    public SpellingPreferencesStoreTests()
    {
        _appMeta = new AppMetaRepository(_environment.ConnectionFactory);
        _store = new SpellingPreferencesStore(_appMeta, _environment.Log);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task RoundTripsAndDefaultsOnCorruptJsonAsync()
    {
        Assert.Equal(SpellingPreferences.Default, await _store.LoadAsync(CancellationToken.None));

        await _store.SaveAsync(new SpellingPreferences(Enabled: false), CancellationToken.None);
        Assert.False((await _store.LoadAsync(CancellationToken.None)).Enabled);

        await _appMeta.SetAsync(AppConstants.META_KEY_SPELLING_PREFERENCES, "{not json", CancellationToken.None);
        Assert.Equal(SpellingPreferences.Default, await _store.LoadAsync(CancellationToken.None));
    }
}