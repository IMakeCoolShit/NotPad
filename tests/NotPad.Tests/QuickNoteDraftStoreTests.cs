using NotPad.Core;
using NotPad.Core.Storage;
using Xunit;

namespace NotPad.Tests;

/// <summary>The quick-note draft survives in a file, empties cleanly, and the last of racing saves wins.</summary>
public sealed class QuickNoteDraftStoreTests : IDisposable
{
    private readonly TestEnvironment _environment = new();
    private readonly QuickNoteDraftStore _store;

    public QuickNoteDraftStoreTests()
    {
        _store = new QuickNoteDraftStore(_environment.Paths, _environment.Log);
    }

    private string DraftPath => Path.Combine(_environment.RootDirectory, AppConstants.QUICK_NOTE_DRAFT_FILE_NAME);

    public void Dispose()
    {
        _store.Dispose();
        _environment.Dispose();
    }

    [Fact]
    public async Task Save_ThenLoad_RoundTripsAsync()
    {
        const string draft = "line one\nline two é中";

        await _store.SaveAsync(draft, CancellationToken.None);

        Assert.Equal(draft, await _store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SaveEmpty_DeletesTheFileAsync()
    {
        await _store.SaveAsync("something", CancellationToken.None);
        Assert.True(File.Exists(DraftPath));

        await _store.SaveAsync(string.Empty, CancellationToken.None);

        Assert.False(File.Exists(DraftPath));
        Assert.Equal(string.Empty, await _store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentSaves_LastOneWinsAsync()
    {
        var saves = Enumerable.Range(0, 20).Select(i => _store.SaveAsync($"draft {i}", CancellationToken.None)).ToList();
        saves.Add(_store.SaveAsync("final", CancellationToken.None));

        await Task.WhenAll(saves);

        Assert.Equal("final", await _store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Missing_LoadsEmptyAsync() => Assert.Equal(string.Empty, await _store.LoadAsync(CancellationToken.None));
}
