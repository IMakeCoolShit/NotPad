using NotPad.Core.Sync;
using Xunit;

namespace NotPad.Tests;

/// <summary>Start-up wiring of spell check and folder sync in <see cref="AppServices"/>, and a clean shutdown.</summary>
public sealed class AppServicesStartupTests
{
    [Fact]
    public Task InitializeAsync_LoadsTheDictionaryAndStartsSyncAsync() =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var syncFolder = Path.Combine(Path.GetTempPath(), "notpad-startup-sync", Guid.NewGuid().ToString("N"));
                try
                {
                    AppServices services = new();
                    await services.InitializeAsync(CancellationToken.None);

                    await HeadlessShell.SettleUntilAsync(() => services.Spelling.IsReady);
                    Assert.False(services.Sync.Preferences.Enabled);
                    Assert.True((await services.SpellingPreferences.LoadAsync(CancellationToken.None)).Enabled);

                    await services.Notes.CreateWithContentAsync("Mirrored", "body", openTab: false, CancellationToken.None);
                    await services.Sync.ConfigureAsync(new SyncPreferences { Enabled = true, FolderPath = syncFolder }, CancellationToken.None);
                    var report = await services.Sync.RunPassNowAsync(CancellationToken.None);

                    Assert.Equal(SyncProblem.None, report.Problem);
                    Assert.True(File.Exists(Path.Combine(syncFolder, "Mirrored.md")));

                    services.Dispose();
                    services.Dispose();   // idempotent
                }
                finally
                {
                    if (Directory.Exists(syncFolder))
                    {
                        Directory.Delete(syncFolder, recursive: true);
                    }
                }

                return true;
            },
            CancellationToken.None);
}