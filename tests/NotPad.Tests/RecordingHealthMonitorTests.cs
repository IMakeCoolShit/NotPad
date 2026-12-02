using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>Stall and lag detection from ffmpeg progress, against an explicit wall clock.</summary>
public sealed class RecordingHealthMonitorTests
{
    private const long US_PER_MS = 1_000;

    [Fact]
    public void BeforeFirstMedia_StaysStarting()
    {
        RecordingHealthMonitor monitor = new();

        Assert.Equal(RecordingHealth.Starting, monitor.Observe(0, Progress(0, 0)));
        Assert.Equal(RecordingHealth.Starting, monitor.Observe(5_000, Progress(0, 0)));
        Assert.Equal(-1, monitor.StreamingSinceWallMs);

        Assert.Equal(RecordingHealth.Healthy, monitor.Observe(6_000, Progress(1, 33)));
        Assert.Equal(6_000, monitor.StreamingSinceWallMs);
    }

    [Fact]
    public void FrameFrozenTwoSeconds_IsStalled()
    {
        RecordingHealthMonitor monitor = new();
        monitor.Observe(0, Progress(30, 1_000));

        Assert.Equal(RecordingHealth.Healthy, monitor.Observe(1_000, Progress(60, 2_000)));
        Assert.NotEqual(RecordingHealth.Stalled, monitor.Observe(2_900, Progress(60, 2_000)));
        Assert.Equal(RecordingHealth.Stalled, monitor.Observe(3_000, Progress(60, 2_000)));
    }

    [Fact]
    public void LagPastThreshold_IsLagging_AndRecoversOnlyBelowHalf()
    {
        RecordingHealthMonitor monitor = new();
        monitor.Observe(0, Progress(1, 1_000));

        Assert.Equal(RecordingHealth.Lagging, monitor.Observe(10_000, Progress(100, 1_000 + 8_400)));
        Assert.Equal(1_600, monitor.LagMs);

        Assert.Equal(RecordingHealth.Lagging, monitor.Observe(11_000, Progress(130, 1_000 + 9_800)));
        Assert.Equal(1_200, monitor.LagMs);

        Assert.Equal(RecordingHealth.Healthy, monitor.Observe(12_000, Progress(160, 1_000 + 11_300)));
        Assert.Equal(700, monitor.LagMs);
    }

    [Fact]
    public void KeepingUp_IsHealthy()
    {
        RecordingHealthMonitor monitor = new();
        monitor.Observe(0, Progress(1, 500));

        for (long second = 1; second <= 10; second++)
        {
            Assert.Equal(RecordingHealth.Healthy, monitor.Observe(second * 1_000, Progress(1 + (second * 30), 500 + (second * 1_000) - 100)));
        }

        Assert.Equal(100, monitor.LagMs);
    }

    private static FfmpegProgress Progress(long frame, long outTimeMs) => new(frame, outTimeMs * US_PER_MS, 0, 0, 1, false);
}
