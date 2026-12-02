using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>ffmpeg's <c>-progress</c> output, one block at a time.</summary>
public sealed class FfmpegProgressParserTests
{
    [Fact]
    public void FullBlock_YieldsSnapshot()
    {
        FfmpegProgressParser parser = new();

        var snapshot = Feed(parser, "frame=120", "fps=30.00", "out_time_us=4000000", "out_time_ms=4000000", "dup_frames=2", "drop_frames=1", "speed=1.01x", "progress=continue");

        Assert.Equal(new FfmpegProgress(120, 4_000_000, 2, 1, 1.01, false), snapshot);
    }

    [Fact]
    public void NotAvailableOutTime_KeepsPreviousValue()
    {
        FfmpegProgressParser parser = new();
        Feed(parser, "out_time_us=2000000", "progress=continue");

        var snapshot = Feed(parser, "out_time_us=N/A", "progress=continue");

        Assert.Equal(2_000_000, snapshot.OutTimeUs);
    }

    [Fact]
    public void NegativeOutTime_KeepsPreviousValue()
    {
        FfmpegProgressParser parser = new();
        Feed(parser, "out_time_us=1000", "progress=continue");

        Assert.Equal(1_000, Feed(parser, "out_time_us=-9223372036854775807", "progress=continue").OutTimeUs);
    }

    [Fact]
    public void Speed_StripsTrailingX()
    {
        FfmpegProgressParser parser = new();

        Assert.Equal(0.974, Feed(parser, "speed=0.974x", "progress=continue").Speed);
        Assert.Equal(0, Feed(parser, "speed=N/A", "progress=continue").Speed);
    }

    [Fact]
    public void ProgressEnd_MarksTheLastBlock()
    {
        FfmpegProgressParser parser = new();

        Assert.True(Feed(parser, "frame=1", "progress=end").IsEnd);
    }

    [Fact]
    public void LinesWithinABlock_YieldNothing()
    {
        FfmpegProgressParser parser = new();

        Assert.Null(parser.Accept("frame=1"));
        Assert.Null(parser.Accept("garbage"));
        Assert.Null(parser.Accept("=x"));
    }

    private static FfmpegProgress Feed(FfmpegProgressParser parser, params string[] lines)
    {
        FfmpegProgress? last = null;
        foreach (var line in lines)
        {
            last = parser.Accept(line) ?? last;
        }

        Assert.NotNull(last);
        return last.Value;
    }
}
