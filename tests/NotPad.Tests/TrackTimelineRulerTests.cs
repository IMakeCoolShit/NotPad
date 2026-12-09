using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>A marker's flag on the ruler never covers a time label: the label steps just clear of it, as in major editors.</summary>
public sealed class TrackTimelineRulerTests
{
    private const double TICK = 100;
    private const double LABEL_WIDTH = 30;

    /// <summary>How far a flag reaches either side of its marker, with the pixel of halo round it.</summary>
    private const double FLAG_REACH = 6;

    [Fact]
    public void RulerLabel_WithNoFlagOnIt_SitsJustRightOfItsTick()
    {
        Assert.Equal(TICK + 3, TrackTimeline.RulerLabelLeft(TICK, LABEL_WIDTH, []));
        Assert.Equal(TICK + 3, TrackTimeline.RulerLabelLeft(TICK, LABEL_WIDTH, [TICK - 20, TICK + LABEL_WIDTH + 20]));
    }

    [Theory]
    [InlineData(TICK)]
    [InlineData(TICK + 10)]
    [InlineData(TICK + LABEL_WIDTH)]
    public void RulerLabel_UnderAFlag_StepsClearOfIt(double flag)
    {
        var left = TrackTimeline.RulerLabelLeft(TICK, LABEL_WIDTH, [flag]);

        Assert.True(left >= flag + FLAG_REACH, $"The label at {left} starts under the flag at {flag}.");
        Assert.True(left + LABEL_WIDTH <= TICK + 3 + LABEL_WIDTH + LABEL_WIDTH + (2 * FLAG_REACH) + 3, "The label wandered far from its tick.");
    }

    [Fact]
    public void RulerLabel_UnderTwoFlags_ClearsBoth_WhateverOrderTheyComeIn()
    {
        var left = TrackTimeline.RulerLabelLeft(TICK, LABEL_WIDTH, [TICK + 18, TICK + 4]);

        Assert.True(left >= TICK + 18 + FLAG_REACH, $"{left}");
    }
}
