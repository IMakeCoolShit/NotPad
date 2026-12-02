using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Imaging;
using Xunit;

namespace NotPad.Tests;

/// <summary>Pins the contract that makes "everything else still works" true.</summary>
/// <remarks>
/// <para>
/// The single most valuable assertion here is that <c>Create()</c> never throws. It is called
/// while building the Capture menu and during startup, on machines the developer will never see:
/// a Wayland laptop, a headless CI container, a Linux box with no <c>libX11</c>. If it threw on
/// any of those, the app would fail to start over a feature the user may not even want.
/// </para>
/// <para>
/// The real GDI and X11 capture paths are not exercised here — they need a live desktop, and a
/// test that grabs the screen would be both flaky and a privacy problem in CI. Those are covered
/// by the manual smoke test.
/// </para>
/// </remarks>
public sealed class ScreenCaptureFactoryTests
{
    private readonly ScreenCaptureFactory _factory =
        new(new SkiaImageCodec(), NullScreenCastTokenStore.Instance, NullLogSink.Instance);

    [Fact]
    public void Create_NeverThrows()
    {
        using var capture = _factory.Create();

        Assert.NotNull(capture);
    }

    [Fact]
    public void Create_CalledRepeatedly_ReturnsIndependentInstances()
    {
        using var first = _factory.Create();
        using var second = _factory.Create();

        Assert.NotSame(first, second);
    }

    [Fact]
    public void Create_SupportedAndReason_AreAlwaysConsistent()
    {
        using var capture = _factory.Create();

        if (capture.IsSupported)
        {
            Assert.Null(capture.UnsupportedReason);
        }
        else
        {
            Assert.False(
                string.IsNullOrWhiteSpace(capture.UnsupportedReason),
                "an unsupported backend must carry a sentence the UI can show as a tooltip");
        }
    }

    [Fact]
    public void Create_OnAPlatformWithABackend_ReportsSupported()
    {
        using var capture = _factory.Create();

        if (OperatingSystem.IsWindows())
        {
            Assert.True(capture.IsSupported, "GDI capture is always available on Windows");
            Assert.NotEmpty(capture.GetDisplays());
            Assert.False(capture.GetVirtualScreenBounds().IsEmpty);
        }
        else if (!OperatingSystem.IsLinux())
        {
            Assert.False(capture.IsSupported, "there is no capture backend outside Windows and Linux");
        }
    }

    [Fact]
    public void Create_DisposedTwice_IsSafe()
    {
        var capture = _factory.Create();

        capture.Dispose();
        capture.Dispose();
    }

    [Fact]
    public void UnsupportedCapture_Capture_ThrowsWithTheReason()
    {
        using UnsupportedScreenCapture capture = new("no X server here");

        var exception = Assert.Throws<ScreenCaptureUnsupportedException>(
            () => capture.Capture(new CaptureRegion(0, 0, 100, 100)));

        Assert.Equal("no X server here", exception.Message);
    }

    [Fact]
    public void UnsupportedCapture_ReportsNoDisplaysAndAnEmptyVirtualScreen()
    {
        using UnsupportedScreenCapture capture = new("headless");

        Assert.False(capture.IsSupported);
        Assert.Equal("headless", capture.UnsupportedReason);
        Assert.False(capture.IsLikelyXWayland);
        Assert.Empty(capture.GetDisplays());
        Assert.True(capture.GetVirtualScreenBounds().IsEmpty);
    }

    [Fact]
    public void UnsupportedCaptureException_IsAScreenCaptureException()
    {
        Assert.IsAssignableFrom<ScreenCaptureException>(new ScreenCaptureUnsupportedException("because"));
    }

    [Theory]
    [InlineData(0, 0, 0, 0, true)]
    [InlineData(0, 0, -1, 10, true)]
    [InlineData(0, 0, 10, 0, true)]
    [InlineData(-1920, 0, 1920, 1080, false)]
    public void CaptureRegion_IsEmpty_DependsOnlyOnSize(int x, int y, int width, int height, bool expected)
    {
        Assert.Equal(expected, new CaptureRegion(x, y, width, height).IsEmpty);
    }

    [Fact]
    public void CaptureRegion_PixelCount_DoesNotOverflowOnALargeDesktop()
    {
        var region = new CaptureRegion(0, 0, 15360, 8640);

        Assert.Equal(132710400L, region.PixelCount);
    }

    [Fact]
    public void CaptureRegion_Intersect_ClipsRatherThanMoving()
    {
        var monitor = new CaptureRegion(-1920, 0, 1920, 1080);
        var virtualScreen = new CaptureRegion(-1920, 0, 3840, 1080);

        Assert.Equal(monitor, monitor.Intersect(virtualScreen));
        Assert.True(monitor.Intersect(new CaptureRegion(0, 0, 1920, 1080)).IsEmpty);
    }

    [Fact]
    public void CapturedFrame_RentsAndReturnsWithoutComplaint()
    {
        CapturedFrame frame = new(64, 32, 64 * 4);

        Assert.Equal(64, frame.Width);
        Assert.Equal(32, frame.Height);
        Assert.Equal(256, frame.Stride);
        Assert.Equal(8192, frame.PixelByteLength);
        Assert.Equal(8192, frame.Span.Length);
        Assert.True(frame.Buffer.Length >= 8192, "the pool may hand back a longer array than was asked for");

        frame.Dispose();
        frame.Dispose();
    }

    [Fact]
    public void CapturedFrame_UsedAfterDispose_Throws()
    {
        CapturedFrame frame = new(8, 8, 32);
        frame.Dispose();

        Assert.Throws<ObjectDisposedException>(() => frame.Buffer);
    }

    [Theory]
    [InlineData(0, 10, 40)]
    [InlineData(10, 0, 40)]
    [InlineData(10, 10, 39)]
    public void CapturedFrame_ImpossibleGeometry_IsRejected(int width, int height, int stride)
    {
        Assert.Throws<ArgumentException>(() => new CapturedFrame(width, height, stride));
    }
}
