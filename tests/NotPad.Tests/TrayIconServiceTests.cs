using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using NotPad.Core;
using NotPad.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>The tray menu's three items run their actions, and showing a tray never throws.</summary>
/// <remarks>The headless platform has no notification area, so this proves the menu wiring, not the icon on a desktop.</remarks>
public sealed class TrayIconServiceTests
{
    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task Menu_OpenQuickNoteExit_RunTheirActions() =>
        _session.Value.Dispatch(
            () =>
            {
                using TrayIconService tray = new(NullLogSink.Instance);
                List<string> ran = [];

                tray.Show(Application.Current!, () => ran.Add("open"), () => ran.Add("quick"), () => ran.Add("exit"));
                tray.Show(Application.Current!, () => ran.Add("again"), () => ran.Add("again"), () => ran.Add("again"));

                Assert.NotNull(tray.Menu);
                var items = tray.Menu.Items.OfType<NativeMenuItem>().Where(item => item is not NativeMenuItemSeparator).ToList();
                Assert.Equal(3, items.Count);
                Assert.Equal($"Open {AppConstants.APP_NAME}", items[0].Header);
                foreach (var item in items)
                {
                    item.Command!.Execute(null);
                }

                Assert.Equal(["open", "quick", "exit"], ran);

                tray.Hide();
                Assert.False(tray.IsShown);
                return true;
            },
            CancellationToken.None);
}
