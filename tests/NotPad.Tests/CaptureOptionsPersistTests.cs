using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Data;
using NotPad.Core.Recording;
using NotPad.Core.Services;
using NotPad.Models;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Capture option saves: however the writes are scheduled, the latest choices are the ones stored.</summary>
public sealed class CaptureOptionsPersistTests
{
    [Fact]
    public async Task TwoQuickChanges_TheLaterOneIsWrittenLastAsync()
    {
        GatedAppMeta appMeta = new();
        CaptureOptionsViewModel options = new(new NoCapture(), appMeta, new ScriptedDialogs(), NullLogSink.Instance);

        // The first save is held up in the database; the second is not, so unordered writes would finish backwards.
        var first = options.SetDelayCommand.ExecuteAsync("1");
        var second = options.SetQualityCommand.ExecuteAsync(nameof(CaptureQuality.High));
        appMeta.ReleaseFirstWrite();
        await Task.WhenAll(first, second);

        Assert.Equal(2, appMeta.Written.Count);
        var last = appMeta.Written[^1];
        Assert.Equal(1, last.DelaySeconds);
        Assert.Equal(CaptureQuality.High, last.Quality);
    }

    /// <summary>Keeps every saved snapshot in commit order; the first write waits until released.</summary>
    private sealed class GatedAppMeta : IAppMetaRepository
    {
        private readonly TaskCompletionSource _firstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writes;

        public List<CapturePreferences> Written { get; } = [];

        public void ReleaseFirstWrite() => _firstWrite.TrySetResult();

        public Task<string?> GetAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

        public Task SetAsync(string key, string? value, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<T?> GetJsonAsync<T>(string key, CancellationToken cancellationToken = default) where T : class =>
            Task.FromResult<T?>(null);

        public async Task SetJsonAsync<T>(string key, T value, CancellationToken cancellationToken = default) where T : class
        {
            if (Interlocked.Increment(ref _writes) == 1)
            {
                await _firstWrite.Task;
            }

            lock (Written)
            {
                Written.Add((CapturePreferences)(object)value);
            }
        }
    }

    /// <summary>A capture service the options never reach in these tests.</summary>
    private sealed class NoCapture : ICaptureService
    {
        public Task<CaptureSupport> GetSupportAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureSupport(true, null, false));

        public Task<IReadOnlyList<CaptureDisplay>> GetDisplaysAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CaptureDisplay>>([]);

        public Task<ScreenshotResult> CaptureScreenshotAsync(CaptureRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task WarmUpRecordingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IRecordingSession> StartRecordingAsync(
            Guid noteId, RecordingOptions options, CaptureRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
