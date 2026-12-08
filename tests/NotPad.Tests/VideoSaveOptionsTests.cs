using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>The save options for an MP4 edit, and the guess at the saved file's size.</summary>
public sealed class VideoSaveOptionsTests
{
    private const long SOURCE_BYTES = 10_000_000;
    private const long SOURCE_MS = 10_000;

    [Fact]
    public void Default_IsWhatSavingAlwaysDid()
    {
        var options = VideoSaveOptions.Default;

        Assert.True(options.IsDefault);
        Assert.Equal(VideoSaveOptions.BALANCED_CRF, options.Crf);
        Assert.Null(options.TargetHeight(2_160));
        Assert.False(new VideoSaveOptions(SaveQuality.Best).IsDefault);
    }

    [Theory]
    [InlineData((int)SaveQuality.Smaller, "28")]
    [InlineData((int)SaveQuality.Balanced, "20")]
    [InlineData((int)SaveQuality.Best, "17")]
    public void Crf_FollowsTheQuality(int quality, string crf) =>
        Assert.Equal(crf, new VideoSaveOptions((SaveQuality)quality).Crf);

    [Fact]
    public void TargetHeight_NeverMakesThePictureBigger()
    {
        Assert.Equal(720, new VideoSaveOptions(Size: SaveSize.Hd720).TargetHeight(1_080));
        Assert.Null(new VideoSaveOptions(Size: SaveSize.Hd720).TargetHeight(720));
        Assert.Null(new VideoSaveOptions(Size: SaveSize.Hd1080).TargetHeight(800));
        Assert.Null(new VideoSaveOptions(Size: SaveSize.Hd720).TargetHeight(null));
    }

    [Fact]
    public void SizesFor_OffersOnlySmallerSizes()
    {
        Assert.Equal([SaveSize.Original, SaveSize.Hd1080, SaveSize.Hd720], VideoSaveOptions.SizesFor(1_440));
        Assert.Equal([SaveSize.Original, SaveSize.Hd720], VideoSaveOptions.SizesFor(1_080));
        Assert.Equal([SaveSize.Original], VideoSaveOptions.SizesFor(720));
    }

    [Fact]
    public void ScaledWidth_KeepsTheShapeAndAnEvenWidth()
    {
        Assert.Equal(1_280, VideoSaveOptions.ScaledWidth(1_920, 1_080, 720));
        Assert.Equal(1_152, VideoSaveOptions.ScaledWidth(1_280, 800, 720));
        Assert.Equal(0, VideoSaveOptions.ScaledWidth(1_280, 0, 720) % 2);
        Assert.Equal("1280 × 720", VideoSaveOptions.Dimensions(1_280, 720));
    }

    [Fact]
    public void EstimateNxrec_IsTheKeptShare()
    {
        Assert.Equal(2_500_000, SaveSizeEstimate.ForNxrec(SOURCE_BYTES, SOURCE_MS, 2_500));
        Assert.Equal(0, SaveSizeEstimate.ForNxrec(SOURCE_BYTES, 0, 2_500));
    }

    [Fact]
    public void EstimateMp4_Default_IsTheOriginalRateForTheKeptLength()
    {
        var bytes = SaveSizeEstimate.ForMp4(SOURCE_BYTES, SOURCE_MS, 5_000, 1_080, hasSound: true, VideoSaveOptions.Default);

        Assert.Equal(5_000_000, bytes);
    }

    [Fact]
    public void EstimateMp4_EachChoice_MovesTheGuessTheRightWay()
    {
        long Estimate(VideoSaveOptions options) => SaveSizeEstimate.ForMp4(SOURCE_BYTES, SOURCE_MS, 5_000, 1_080, hasSound: true, options);
        var balanced = Estimate(VideoSaveOptions.Default);

        Assert.True(Estimate(new VideoSaveOptions(SaveQuality.Smaller)) < balanced / 2);
        Assert.True(Estimate(new VideoSaveOptions(SaveQuality.Best)) > balanced * 3 / 2);
        Assert.InRange(Estimate(new VideoSaveOptions(Size: SaveSize.Hd720)), balanced / 2, balanced * 3 / 4);
        Assert.Equal(balanced - (5 * (long)SaveSizeEstimate.AUDIO_BYTES_PER_SECOND), Estimate(new VideoSaveOptions(WithoutSound: true)));
        Assert.Equal(0, SaveSizeEstimate.ForMp4(SOURCE_BYTES, SOURCE_MS, 0, 1_080, true, VideoSaveOptions.Default));
    }

    [Theory]
    [InlineData(500_000L, "under 1 MB")]
    [InlineData(2_621_440L, "about 2.5 MB")]
    [InlineData(14_680_064L, "about 14 MB")]
    public void Describe_SaysItAsAGuess(long bytes, string expected) =>
        Assert.Equal(expected, SaveSizeEstimate.Describe(bytes));
}
