using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Playback ticking on the screen's own frames, so each picture goes up on a refresh rather than an uneven timer.</summary>
public sealed class PlaybackClockTests
{
    [Fact]
    public void TickOnFrames_TicksOnEachScreenFrame_WhileRunning_AndStopsAskingOnceStopped()
    {
        ManualTimeProvider time = new();
        var ticks = 0;
        using PlaybackClock clock = new(time, () => ticks++);
        List<Action<TimeSpan>> requested = [];
        clock.TickOnFrames(requested.Add);

        Assert.Empty(requested);
        clock.Start();
        Assert.Single(requested);

        requested[0](TimeSpan.Zero);
        Assert.Equal(1, ticks);
        Assert.Equal(2, requested.Count);

        clock.Stop();
        requested[1](TimeSpan.Zero);
        Assert.Equal(1, ticks);
        Assert.Equal(2, requested.Count);
    }

    [Fact]
    public void TickOnFrames_AsksForOneFrameAtATime()
    {
        ManualTimeProvider time = new();
        using PlaybackClock clock = new(time, () => { });
        List<Action<TimeSpan>> requested = [];
        clock.TickOnFrames(requested.Add);

        clock.Start();
        clock.Stop();
        clock.Start();

        Assert.Single(requested);
    }
}
