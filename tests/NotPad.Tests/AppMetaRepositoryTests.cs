using NotPad.Core;
using NotPad.Core.Data;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers the key/value store the app remembers itself with between runs.</summary>
/// <remarks>
/// <para>
/// The behaviour worth pinning is the upsert: window bounds and capture options are written on
/// every close, so a <c>SetAsync</c> that inserted rather than upserted would fail on the second
/// run with a primary-key violation, on a path nobody exercises during development because it
/// only happens after a real restart.
/// </para>
/// <para>
/// <c>GetJsonAsync_UnparseableValue_ReturnsNull</c> pins the deliberate decision that a
/// remembered preference is never worth failing startup over.
/// </para>
/// </remarks>
public sealed class AppMetaRepositoryTests : IAsyncLifetime
{
    private readonly TestEnvironment _environment = new();
    private readonly AppMetaRepository _repository;

    public AppMetaRepositoryTests()
    {
        _repository = new AppMetaRepository(_environment.ConnectionFactory);
    }

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task GetAsync_MissingKey_ReturnsNullAsync()
    {
        Assert.Null(await _repository.GetAsync("never-written", CancellationToken.None));
    }

    [Fact]
    public async Task SetAsync_ThenGetAsync_RoundTripsAsync()
    {
        await _repository.SetAsync(AppConstants.META_KEY_ACTIVE_NOTE_ID, "abc", CancellationToken.None);

        Assert.Equal("abc", await _repository.GetAsync(AppConstants.META_KEY_ACTIVE_NOTE_ID, CancellationToken.None));
    }

    [Fact]
    public async Task SetAsync_CalledTwice_OverwritesRatherThanFailingAsync()
    {
        await _repository.SetAsync(AppConstants.META_KEY_SIDE_PANEL_WIDTH, "220", CancellationToken.None);
        await _repository.SetAsync(AppConstants.META_KEY_SIDE_PANEL_WIDTH, "340", CancellationToken.None);

        Assert.Equal("340", await _repository.GetAsync(AppConstants.META_KEY_SIDE_PANEL_WIDTH, CancellationToken.None));
    }

    [Fact]
    public async Task SetAsync_NullValue_StoresSqlNullAndReadsBackAsNullAsync()
    {
        await _repository.SetAsync(AppConstants.META_KEY_ACTIVE_NOTE_ID, "abc", CancellationToken.None);
        await _repository.SetAsync(AppConstants.META_KEY_ACTIVE_NOTE_ID, null, CancellationToken.None);

        Assert.Null(await _repository.GetAsync(AppConstants.META_KEY_ACTIVE_NOTE_ID, CancellationToken.None));
    }

    [Fact]
    public async Task SetJsonAsync_ThenGetJsonAsync_RoundTripsEveryFieldAsync()
    {
        StoredBounds bounds = new() { X = 12, Y = 34, Width = 800, Height = 600, Maximised = true };

        await _repository.SetJsonAsync(AppConstants.META_KEY_MAIN_WINDOW_BOUNDS, bounds, CancellationToken.None);

        var loaded = await _repository.GetJsonAsync<StoredBounds>(AppConstants.META_KEY_MAIN_WINDOW_BOUNDS, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(12, loaded.X);
        Assert.Equal(34, loaded.Y);
        Assert.Equal(800, loaded.Width);
        Assert.Equal(600, loaded.Height);
        Assert.True(loaded.Maximised);
    }

    [Fact]
    public async Task GetJsonAsync_MissingKey_ReturnsNullAsync()
    {
        Assert.Null(await _repository.GetJsonAsync<StoredBounds>("never-written", CancellationToken.None));
    }

    [Fact]
    public async Task GetJsonAsync_UnparseableValue_ReturnsNullRatherThanThrowingAsync()
    {
        await _repository.SetAsync(AppConstants.META_KEY_CAPTURE_OPTIONS, "{ this is not json", CancellationToken.None);

        Assert.Null(await _repository.GetJsonAsync<StoredBounds>(AppConstants.META_KEY_CAPTURE_OPTIONS, CancellationToken.None));
    }

    /// <summary>Stands in for the real persisted shapes, which live in the UI layer.</summary>
    private sealed class StoredBounds
    {
        public int X { get; set; }

        public int Y { get; set; }

        public int Width { get; set; }

        public int Height { get; set; }

        public bool Maximised { get; set; }
    }
}
