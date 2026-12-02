using Avalonia.Controls;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>Which closes hide the shell to the tray: only a user's title-bar close, with the setting on, outside shutdown.</summary>
public sealed class MainWindowCloseTests
{
    [Theory]
    [InlineData(WindowCloseReason.WindowClosing, false, true, false, true)]
    [InlineData(WindowCloseReason.WindowClosing, true, true, false, false)]
    [InlineData(WindowCloseReason.WindowClosing, false, false, false, false)]
    [InlineData(WindowCloseReason.WindowClosing, false, true, true, false)]
    [InlineData(WindowCloseReason.ApplicationShutdown, false, true, false, false)]
    [InlineData(WindowCloseReason.OSShutdown, false, true, false, false)]
    [InlineData(WindowCloseReason.OwnerWindowClosing, false, true, false, false)]
    [InlineData(WindowCloseReason.Undefined, false, true, false, false)]
    [InlineData(WindowCloseReason.OSShutdown, true, false, true, false)]
    public void ShouldHideToTray_OnlyForAUserCloseWithTheSettingOn(
        WindowCloseReason reason,
        bool isProgrammatic,
        bool keepRunningInTray,
        bool shuttingDown,
        bool expected) =>
        Assert.Equal(expected, MainWindow.ShouldHideToTray(reason, isProgrammatic, keepRunningInTray, shuttingDown));
}
