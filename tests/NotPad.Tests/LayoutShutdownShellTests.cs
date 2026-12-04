using NotPad.Core;
using Xunit;

namespace NotPad.Tests;

/// <summary>The layout written at shutdown through the real shell: only a layout that was actually restored is saved.</summary>
public sealed class LayoutShutdownShellTests
{
    private const string STORED_WIDTH = "321";

    [Fact]
    public Task Shutdown_BeforeTheLayoutIsRestored_KeepsTheSavedLayoutAsync() =>
        TestHeadless.Session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                var (window, viewModel, services) = await HeadlessShell.StartAsync(initialize: false);
                try
                {
                    await services.AppMeta.SetAsync(AppConstants.META_KEY_SIDE_PANEL_WIDTH, STORED_WIDTH, CancellationToken.None);
                    await services.AppMeta.SetAsync(AppConstants.META_KEY_SIDE_PANEL_VISIBLE, bool.FalseString, CancellationToken.None);

                    // The user closes the window while startup is still reading the database.
                    await viewModel.ShutdownAsync();

                    Assert.Equal(STORED_WIDTH, await services.AppMeta.GetAsync(AppConstants.META_KEY_SIDE_PANEL_WIDTH, CancellationToken.None));
                    Assert.Equal(bool.FalseString, await services.AppMeta.GetAsync(AppConstants.META_KEY_SIDE_PANEL_VISIBLE, CancellationToken.None));
                }
                finally
                {
                    window.Close();
                    viewModel.Dispose();
                    services.Dispose();
                }

                return true;
            },
            CancellationToken.None);
}
