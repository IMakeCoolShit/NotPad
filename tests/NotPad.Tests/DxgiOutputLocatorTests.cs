using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Capture.Windows;
using Xunit;

namespace NotPad.Tests;

/// <summary>Picking the Desktop Duplication output (and so the adapter) that shows a capture region.</summary>
public sealed class DxgiOutputLocatorTests
{
    private static readonly CaptureRegion _left = new(0, 0, 1920, 1080);
    private static readonly CaptureRegion _right = new(1920, 0, 2560, 1440);

    private static readonly DxgiOutput[] _outputs =
    [
        new(0, 0, @"\\.\DISPLAY1", _left, 0x10DE),
        new(1, 0, @"\\.\DISPLAY2", _right, 0x1002)
    ];

    [Fact]
    public void Match_ByDeviceName()
    {
        CaptureDisplay display = new(@"\\.\display2", "Right", new CaptureRegion(1, 1, 1, 1), false);

        Assert.Same(_outputs[1], DxgiOutputLocator.Match(_outputs, display, new CaptureRegion(2000, 100, 640, 480)));
    }

    [Fact]
    public void Match_ByBounds_WhenTheNameIsUnknown()
    {
        CaptureDisplay display = new("other", "Left", _left, true);

        Assert.Same(_outputs[0], DxgiOutputLocator.Match(_outputs, display, new CaptureRegion(10, 10, 100, 100)));
    }

    [Fact]
    public void Match_RegionOutsideTheOutput_IsNull()
    {
        CaptureDisplay display = new(@"\\.\DISPLAY1", "Left", _left, true);

        Assert.Null(DxgiOutputLocator.Match(_outputs, display, new CaptureRegion(1800, 0, 400, 300)));
    }

    [Fact]
    public void Match_NoOutputs_IsNull()
    {
        CaptureDisplay display = new(@"\\.\DISPLAY1", "Left", _left, true);

        Assert.Null(DxgiOutputLocator.Match([], display, _left));
    }

    [Fact]
    public void Enumerate_DoesNotThrow_AndNamesEveryOutput()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var outputs = DxgiOutputLocator.Enumerate(NullLogSink.Instance);

        Assert.All(outputs, output => Assert.False(string.IsNullOrWhiteSpace(output.DeviceName)));
    }
}
