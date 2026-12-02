using Avalonia.Styling;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>The theme choice persists and is read back on the next start.</summary>
public sealed class ThemeControllerTests
{
    private sealed class FakeAppMeta : IAppMetaRepository
    {
        private readonly Dictionary<string, string?> _values = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_values.TryGetValue(key, out var v) ? v : null);

        public Task SetAsync(string key, string? value, CancellationToken cancellationToken = default)
        {
            _values[key] = value;
            return Task.CompletedTask;
        }

        public Task<T?> GetJsonAsync<T>(string key, CancellationToken cancellationToken = default) where T : class =>
            Task.FromResult<T?>(null);

        public Task SetJsonAsync<T>(string key, T value, CancellationToken cancellationToken = default) where T : class =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task DefaultsToDarkWhenNothingStoredAsync()
    {
        var controller = new ThemeController(new FakeAppMeta(), NullLogSink.Instance);
        await controller.InitialiseAsync();
        Assert.Equal(ThemeVariant.Dark, controller.Current);
    }

    [Fact]
    public async Task PersistsAndReadsBackTheChoiceAsync()
    {
        var meta = new FakeAppMeta();

        var first = new ThemeController(meta, NullLogSink.Instance);
        await first.SetAsync(ThemeVariant.Light);
        Assert.Equal(ThemeVariant.Light, first.Current);
        Assert.Equal("Light", await meta.GetAsync(AppConstants.META_KEY_THEME_VARIANT));

        // A fresh controller (next launch) reads the stored variant.
        var second = new ThemeController(meta, NullLogSink.Instance);
        await second.InitialiseAsync();
        Assert.Equal(ThemeVariant.Light, second.Current);
    }
}
