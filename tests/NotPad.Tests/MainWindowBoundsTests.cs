using NotPad.Models;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>Stored window bounds are restored only where the user can reach the window.</summary>
public sealed class MainWindowBoundsTests
{
    private static readonly ScreenRect[] _twoScreens = [new(0, 0, 1920, 1040), new(1920, 0, 2560, 1400)];

    [Theory]
    [InlineData(100, 100, true)]
    [InlineData(3000, 200, true)]
    [InlineData(-8, -8, true)]
    // Where Windows parks a minimised window.
    [InlineData(-32000, -32000, false)]
    // On a monitor to the left that has since been unplugged.
    [InlineData(-1900, 100, false)]
    // Past the right-hand screen.
    [InlineData(4500, 100, false)]
    // Only a sliver on screen.
    [InlineData(4450, 100, false)]
    public void IsOnAScreen_NeedsAReachablePartOnSomeWorkingArea(int x, int y, bool expected) =>
        Assert.Equal(expected, MainWindow.IsOnAScreen(new WindowBounds { X = x, Y = y, Width = 800, Height = 600 }, _twoScreens));

    [Fact]
    public void IsOnAScreen_NoScreensKnown_KeepsTheBounds() =>
        Assert.True(MainWindow.IsOnAScreen(new WindowBounds { X = -32000, Y = -32000, Width = 800, Height = 600 }, []));
}
