using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Louder and quieter stretches and sound fades at the parts' edges: kept in the edit like any other change, followed
/// by playback sample for sample, and turned into one volume filter for a save in result time.
/// </summary>
public sealed class SoundShapingTests
{
    [Fact]
    public void SetVolume_ReplacesWhatWasThere_AndOneBringsItBack()
    {
        var edits = EditDecisionList.Whole(10_000).SetVolume(1_000, 5_000, 2).SetVolume(3_000, 4_000, 0.5);

        Assert.Equal(
            [new VolumeRange(new TimeRange(1_000, 3_000), 2), new VolumeRange(new TimeRange(3_000, 4_000), 0.5), new VolumeRange(new TimeRange(4_000, 5_000), 2)],
            edits.Volumes);
        Assert.Equal(0.5, edits.VolumeAt(3_500));
        Assert.Equal(1, edits.VolumeAt(6_000));
        Assert.True(edits.HasChanges);

        var back = edits.SetVolume(0, 10_000, 1);
        Assert.Empty(back.Volumes);
        Assert.False(back.HasChanges);
        Assert.True(back.IsSameEdit(EditDecisionList.Whole(10_000)));
    }

    [Fact]
    public void SetVolume_KeepsWithinWhatCanBeAskedFor()
    {
        var edits = EditDecisionList.Whole(10_000).SetVolume(0, 1_000, 40);

        Assert.Equal(SoundShaping.MAX_GAIN, edits.VolumeAt(500));
    }

    [Fact]
    public void PartFade_SitsOnItsPartsEdge_AndFollowsItWhenThePartChanges()
    {
        var edits = EditDecisionList.Whole(10_000).Split(4_000).WithPartFade(4_000, FadeEdge.In, 1_000).WithPartFade(4_000, FadeEdge.Out, 20_000);

        Assert.Equal([new PartSoundFade(4_000, FadeEdge.In, 1_000), new PartSoundFade(4_000, FadeEdge.Out, 4_000)], edits.PartFades);

        // Joined back into one part, the fade in goes to that part's start and the fade out to its end.
        var joined = edits.Join(4_000);
        Assert.Equal([new PartSoundFade(0, FadeEdge.In, 1_000), new PartSoundFade(10_000, FadeEdge.Out, 4_000)], joined.PartFades);

        // A fade of no length is taken away.
        Assert.Empty(joined.WithPartFade(0, FadeEdge.In, 0).WithPartFade(10_000, FadeEdge.Out, 0).PartFades);
    }

    [Fact]
    public void GainAt_RampsThroughAFade_TimesTheVolume()
    {
        var edits = EditDecisionList.Whole(10_000).SetVolume(0, 10_000, 2).WithPartFade(0, FadeEdge.In, 1_000).WithPartFade(10_000, FadeEdge.Out, 2_000);

        Assert.Equal(0, SoundShaping.GainAt(edits, 0), 6);
        Assert.Equal(1, SoundShaping.GainAt(edits, 500), 6);
        Assert.Equal(2, SoundShaping.GainAt(edits, 5_000), 6);
        Assert.Equal(1, SoundShaping.GainAt(edits, 9_000), 6);
    }

    [Fact]
    public void VolumeFilter_IsInResultTime_AfterACut()
    {
        // Cut [2000, 3000); half volume over [4000, 5000) of the source is [3000, 4000) of the result.
        var edits = EditDecisionList.Whole(6_000).Cut(2_000, 3_000).SetVolume(4_000, 5_000, 0.5).WithPartFade(3_000, FadeEdge.In, 500);

        var filter = SoundShaping.VolumeFilter(edits);

        Assert.Equal("volume=volume='if(gte(t,3)*lt(t,4),0.5,1)*if(gte(t,2)*lt(t,2.5),(t-2)/(2.5-2),1)':eval=frame", filter);
        Assert.Null(SoundShaping.VolumeFilter(EditDecisionList.Whole(6_000)));
    }

    [Fact]
    public void Apply_ScalesEachFrameByTheGainAtItsMoment()
    {
        float[] samples = [1, 1, 1, 1, 1, 1];
        var bytes = System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan());

        // Two channels at 1000 frames a second: frames at 0, 1 and 2 ms of source.
        SoundShaping.Apply(bytes, 2, 1_000, 0, 1, ms => ms >= 1 ? 0.5 : 1);

        Assert.Equal([1f, 1f, 0.5f, 0.5f, 0.5f, 0.5f], samples);
    }

    [Fact]
    public void Mp4Cutter_PutsTheVolumeFilterOnTheJoinedSound()
    {
        var edits = EditDecisionList.Whole(6_000).SetVolume(1_000, 2_000, 0.5);

        var arguments = Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: true, FfmpegArgumentsBuilder.LIBX264, "out.part");
        var graph = arguments[arguments.ToList().IndexOf("-filter_complex") + 1];

        Assert.Contains("volume=volume='if(gte(t,1)*lt(t,2),0.5,1)':eval=frame", graph, StringComparison.Ordinal);
    }
}
