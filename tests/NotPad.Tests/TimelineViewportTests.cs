using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The part of a recording the editor's lanes show: zooming about a moment, scrolling, the wheel, and following the playhead.</summary>
public sealed class TimelineViewportTests
{
    private const double DURATION_MS = 60_000;

    [Fact]
    public void Reset_ShowsTheWholeRecording()
    {
        var viewport = Make();

        Assert.Equal(0, viewport.StartMs);
        Assert.Equal(DURATION_MS, viewport.LengthMs);
        Assert.False(viewport.IsZoomed);
        Assert.True(viewport.CanZoomIn);
    }

    [Fact]
    public void ZoomBy_KeepsTheAnchorWhereItIsOnScreen()
    {
        var viewport = Make();

        viewport.ZoomBy(4, 15_000);

        Assert.Equal(15_000, viewport.LengthMs);
        Assert.Equal(11_250, viewport.StartMs, 6);

        // The anchor was a quarter of the way along before, and still is.
        Assert.Equal(0.25, (15_000 - viewport.StartMs) / viewport.LengthMs, 6);
        Assert.True(viewport.IsZoomed);
    }

    [Fact]
    public void ZoomBy_NeverShowsLessThanASecondOrMoreThanTheRecording()
    {
        var viewport = Make();

        viewport.ZoomBy(1_000, 30_000);
        Assert.Equal(TimelineViewport.MIN_VISIBLE_MS, viewport.LengthMs);
        Assert.False(viewport.CanZoomIn);

        viewport.ZoomBy(0.0001, 30_000);
        Assert.Equal(DURATION_MS, viewport.LengthMs);
        Assert.Equal(0, viewport.StartMs);
    }

    [Fact]
    public void ZoomBy_NearAnEnd_StaysInsideTheRecording()
    {
        var viewport = Make();
        viewport.ZoomBy(4, DURATION_MS);

        Assert.Equal(15_000, viewport.LengthMs);
        Assert.Equal(DURATION_MS, viewport.EndMs, 6);
    }

    [Fact]
    public void ScrollBy_StopsAtEitherEnd()
    {
        var viewport = Make();
        viewport.ZoomBy(6, 0);

        viewport.ScrollBy(-5_000);
        Assert.Equal(0, viewport.StartMs);

        viewport.ScrollBy(1_000_000);
        Assert.Equal(viewport.MaxStartMs, viewport.StartMs);
        Assert.Equal(DURATION_MS, viewport.EndMs);
    }

    [Fact]
    public void StartMs_SetByTheScrollBar_IsClampedToTheRecording()
    {
        var viewport = Make();
        viewport.ZoomBy(6, 0);

        viewport.StartMs = 55_000;

        Assert.Equal(50_000, viewport.StartMs);
    }

    [Fact]
    public void Wheel_WithCtrlZoomsAboutThePointer_AndWithoutItScrollsOnlyWhenZoomed()
    {
        var viewport = Make();

        Assert.False(viewport.Wheel(0, -1, zoom: false, anchorMs: 0));
        Assert.True(viewport.Wheel(0, 1, zoom: true, anchorMs: 30_000));
        Assert.Equal(30_000, viewport.LengthMs);
        Assert.Equal(15_000, viewport.StartMs);

        // Wheel down scrolls on in time, a tenth of what is shown per notch; the sideways wheel does too.
        Assert.True(viewport.Wheel(0, -1, zoom: false, anchorMs: 0));
        Assert.Equal(18_000, viewport.StartMs);
        Assert.True(viewport.Wheel(1, 0, zoom: false, anchorMs: 0));
        Assert.Equal(15_000, viewport.StartMs);

        Assert.True(viewport.Wheel(0, -1, zoom: true, anchorMs: 30_000));
        Assert.False(viewport.IsZoomed);
    }

    [Fact]
    public void Reveal_WhilePlaying_PagesOnNearTheRightEdge()
    {
        var viewport = Make();
        viewport.ZoomBy(6, 0);

        viewport.Reveal(9_000, playing: true);
        Assert.Equal(0, viewport.StartMs);

        viewport.Reveal(9_600, playing: true);
        Assert.Equal(9_600 - (10_000 * TimelineViewport.FOLLOW_LEAD), viewport.StartMs, 6);
    }

    [Fact]
    public void Reveal_WhenStoppedOutOfSight_CentresThePlayhead()
    {
        var viewport = Make();
        viewport.ZoomBy(6, 0);

        viewport.Reveal(9_900, playing: false);
        Assert.Equal(0, viewport.StartMs);

        viewport.Reveal(40_000, playing: false);
        Assert.Equal(35_000, viewport.StartMs);
    }

    [Fact]
    public void Changed_IsRaisedOncePerChangeAndNotForNoChange()
    {
        var viewport = Make();
        var changes = 0;
        viewport.Changed += (_, _) => changes++;

        viewport.ZoomBy(2, 0);
        viewport.ScrollBy(0);
        viewport.Fit();
        viewport.Fit();

        Assert.Equal(2, changes);
    }

    [Fact]
    public void Rebase_NotZoomed_ShowsTheWholeNewLength()
    {
        var viewport = Make();

        viewport.Rebase(40_000);

        Assert.Equal((0d, 40_000d, 40_000d), (viewport.StartMs, viewport.LengthMs, viewport.DurationMs));
        Assert.False(viewport.IsZoomed);
    }

    [Fact]
    public void Rebase_Zoomed_KeepsTheZoomAndStart_WithinTheNewLength()
    {
        var viewport = Make();
        viewport.ShowRange(20_000, 30_000);

        viewport.Rebase(50_000);
        Assert.Equal((20_000d, 10_000d), (viewport.StartMs, viewport.LengthMs));

        viewport.Rebase(25_000);
        Assert.Equal(25_000, viewport.EndMs, 6);
        Assert.Equal(10_000, viewport.LengthMs, 6);
        Assert.True(viewport.IsZoomed);
    }

    private static TimelineViewport Make()
    {
        TimelineViewport viewport = new();
        viewport.Reset(DURATION_MS);
        return viewport;
    }
}
