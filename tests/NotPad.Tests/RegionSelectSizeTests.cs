using Avalonia;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The capture overlay covers every monitor whatever scaling the window ends up with.</summary>
/// <remarks>
/// The bug: the overlay was sized with the primary monitor's scaling, but Windows gives it the scaling of the
/// monitor it mostly lands on. A 150% laptop beside a 100% 4K screen left part of the 4K screen uncovered.
/// </remarks>
public sealed class RegionSelectSizeTests
{
    /// <summary>A 2880x1800 laptop at 150% with a 3840x2160 screen at 100% to its right.</summary>
    private static readonly PixelRect _mixedDpiUnion = new(0, 0, 2880 + 3840, 2160);

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.5)]
    [InlineData(1.25)]
    public void LogicalSize_AtTheWindowsOwnScaling_CoversTheUnionExactly(double windowScaling)
    {
        var size = RegionSelectWindow.LogicalSizeFor(_mixedDpiUnion, windowScaling);

        Assert.Equal(_mixedDpiUnion.Width, size.Width * windowScaling, 6);
        Assert.Equal(_mixedDpiUnion.Height, size.Height * windowScaling, 6);
    }
}
