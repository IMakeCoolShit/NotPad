using NotPad.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>A broken video is not re-thumbnailed on every refresh, but a re-written one is.</summary>
public sealed class ThumbnailFailureCacheTests
{
    private static readonly DateTime _written = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    [Fact]
    public void AfterFailure_SameFileIsSkipped()
    {
        ThumbnailFailureCache cache = new();
        var id = Guid.NewGuid();
        Assert.False(cache.ShouldSkip(id, 100, _written));

        cache.RecordFailure(id, 100, _written);

        Assert.True(cache.ShouldSkip(id, 100, _written));
        Assert.False(cache.ShouldSkip(Guid.NewGuid(), 100, _written));
    }

    [Fact]
    public void ChangedFile_IsRetried()
    {
        ThumbnailFailureCache cache = new();
        var id = Guid.NewGuid();
        cache.RecordFailure(id, 100, _written);

        Assert.False(cache.ShouldSkip(id, 101, _written));
        Assert.False(cache.ShouldSkip(id, 100, _written.AddSeconds(1)));
    }

    [Fact]
    public void Forget_Clears()
    {
        ThumbnailFailureCache cache = new();
        var id = Guid.NewGuid();
        cache.RecordFailure(id, 100, _written);

        cache.Forget(id);

        Assert.False(cache.ShouldSkip(id, 100, _written));
    }
}
