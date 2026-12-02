using NotPad.Core;
using NotPad.Models;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The box opens on the screen in use, where it was left there, and never off-screen.</summary>
public sealed class QuickCapturePlacementTests
{
    private static readonly ScreenRect _primary = new(0, 0, 1920, 1040);
    private static readonly ScreenRect _secondary = new(1920, 0, 2560, 1400);

    [Fact]
    public void NoneStored_CentresInTheUpperThird()
    {
        var (x, y, width) = QuickCapturePlacement.Place(_primary, 1d, stored: null, AppConstants.QUICK_CAPTURE_DEFAULT_WIDTH);

        Assert.Equal(AppConstants.QUICK_CAPTURE_DEFAULT_WIDTH, width);
        Assert.Equal((1920 - 560) / 2, x);
        Assert.Equal((1040 - 150) / 3, y);
    }

    [Fact]
    public void StoredOffScreen_IsClampedIntoTheWorkingArea()
    {
        BoxPlacement stored = new() { ScreenKey = "gone", X = 5000, Y = -300, Width = 4000 };

        var (x, y, width) = QuickCapturePlacement.Place(_primary, 2d, stored, AppConstants.QUICK_CAPTURE_DEFAULT_WIDTH);

        Assert.Equal(960d, width);
        Assert.Equal(0, x);
        Assert.Equal(0, y);
    }

    [Fact]
    public void StoredInside_IsKept()
    {
        BoxPlacement stored = new() { ScreenKey = "s", X = 2000, Y = 100, Width = 700 };

        Assert.Equal((2000, 100, 700d), QuickCapturePlacement.Place(_secondary, 1d, stored, AppConstants.QUICK_CAPTURE_DEFAULT_WIDTH));
    }

    [Fact]
    public void ChooseScreen_FollowsThePointElseThePrimary()
    {
        ScreenRect[] screens = [_primary, _secondary];

        Assert.Equal(1, QuickCapturePlacement.ChooseScreen(screens, screens, (2500, 500)));
        Assert.Equal(0, QuickCapturePlacement.ChooseScreen(screens, screens, (-50, -50)));
        Assert.Equal(0, QuickCapturePlacement.ChooseScreen(screens, screens, point: null));
    }

    [Fact]
    public void ScreenKey_IsInvariant() => Assert.Equal("1920,0,2560x1400", QuickCapturePlacement.ScreenKey(_secondary));
}
