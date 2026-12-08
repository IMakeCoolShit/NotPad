using System.Globalization;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Caption styles laid out where they belong, words sized for a phone's shape when saved for one (not a wide picture's
/// shrunk into it), and "Fill the frame" following what the edit points at; saved for real through ffmpeg.
/// </summary>
public sealed class CaptionStyleTests
{
    private const int SECONDS = 3;
    private const int WIDTH = 640;
    private const int HEIGHT = 360;
    private const double WINDOW_SHARE = 0.32;

    [Fact]
    public void Styles_SitWhereTheyBelong()
    {
        var lowerThird = AreaOf(CaptionCard.LowerThird, CaptionPlacement.Bottom, "Founder");
        Assert.True(lowerThird.X < 0.1 && lowerThird.Y + lowerThird.Height > 0.75, $"{lowerThird}");

        var statement = AreaOf(CaptionCard.Statement, CaptionPlacement.Middle);
        Assert.InRange(statement.X + (statement.Width / 2), 0.48, 0.52);
        Assert.InRange(statement.Y + (statement.Height / 2), 0.45, 0.55);

        var subtitle = AreaOf(CaptionCard.Subtitle, CaptionPlacement.Bottom);
        Assert.True(subtitle.Y > 0.7, $"{subtitle}");

        var label = AreaOf(CaptionCard.Label, CaptionPlacement.Top);
        Assert.True(label.Y < 0.15 && label.Height < statement.Height, $"{label}");

        Assert.True(new Caption(Guid.Empty, "x", default, default, default, Card: CaptionCard.LowerThird).HasSubtitle);
        Assert.False(new Caption(Guid.Empty, "x", default, default, default, Card: CaptionCard.Subtitle).HasSubtitle);
        Assert.False(new Caption(Guid.Empty, "x", default, default, default, Card: CaptionCard.Label).HasSubtitle);
    }

    [Theory]
    [InlineData("Record your screen", 102f, 742f)]
    [InlineData("Any line becomes a todo, all in one panel", 63f, 742f)]
    [InlineData("Jump to any note in a keystroke", 63f, 400f)]
    public void Fitted_TooWide_ShrinksToFit_RatherThanCuttingTheWordsShort(string text, float size, float room)
    {
        var (fitted, font) = PictureLooksPainter.Fitted(text, size, room);
        using (font)
        {
            Assert.Equal(text, fitted);
            Assert.True(font.MeasureText(fitted) <= room, $"{font.MeasureText(fitted)} > {room}");
            Assert.True(font.Size < size);
        }
    }

    [Fact]
    public void Words_OnATallPicture_AreAFifthBigger_AndClearOfThePhonesOwnWords()
    {
        var caption = new Caption(Guid.Empty, "Hello", CaptionPlacement.Bottom, CaptionSize.Medium, new TimeRange(0, 1));

        var wide = PictureLooksPainter.CaptionArea(caption, 1920, 1080)!.Value;
        var tall = PictureLooksPainter.CaptionArea(caption, 1080, 1920)!.Value;

        Assert.Equal(wide.Height * 1080 * 1.2, tall.Height * 1920, 1);
        Assert.True(tall.Bottom <= 0.8, $"{tall}");
    }

    [Fact]
    public void ShapedSave_LaysTheWordsOverTheShape_AndFillFollowsWithAPerspective()
    {
        var edits = EditDecisionList.Whole(SECONDS * 1_000);
        edits = edits.WithLooks(edits.Looks.WithCaption(new Caption(Guid.NewGuid(), "Hi", CaptionPlacement.Bottom, CaptionSize.Medium, new TimeRange(0, 1_000))));

        var fitted = string.Join(' ', Mp4Cutter.BuildArguments("in.mp4", edits, false, FfmpegArgumentsBuilder.LIBX264, "out.mp4", new VideoSaveOptions(Shape: SaveShape.Tall), HEIGHT, WIDTH, ["c.png"]));
        Assert.True(fitted.IndexOf("boxblur", StringComparison.Ordinal) < fitted.IndexOf("[1:v]overlay", StringComparison.Ordinal), fitted);

        var filled = string.Join(' ', Mp4Cutter.BuildArguments(
            "in.mp4", edits, false, FfmpegArgumentsBuilder.LIBX264, "out.mp4", new VideoSaveOptions(Shape: SaveShape.Tall, FillFrame: true), HEIGHT, WIDTH, ["c.png"]));
        Assert.Contains("perspective=", filled, StringComparison.Ordinal);
        Assert.Contains("scale=1080:1920", filled, StringComparison.Ordinal);
        Assert.DoesNotContain("boxblur", filled, StringComparison.Ordinal);
        Assert.True(filled.IndexOf("perspective=", StringComparison.Ordinal) < filled.IndexOf("[1:v]overlay", StringComparison.Ordinal), filled);
    }

    [Fact]
    public void FocusTrack_FollowsAMark_AndHoldsAfter()
    {
        var edits = EditDecisionList.Whole(8_000);
        edits = edits.WithLooks(edits.Looks.WithMark(new PictureMark(Guid.NewGuid(), MarkShape.Box, new PictureRect(0.8, 0.4, 0.1, 0.1), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium, new TimeRange(3_000, 5_000))));

        var track = Reframe.FocusTrack(edits);

        Assert.InRange(ValueAt(track, 4_000), 0.8, 0.9);
        Assert.InRange(ValueAt(track, 7_500), 0.8, 0.9);
        Assert.DoesNotContain("if(", Reframe.Expression(track, "t"), StringComparison.Ordinal);
    }

    [Fact]
    public void FocusTrack_EasesInAndOut_RatherThanStartingAndStoppingDead()
    {
        var edits = EditDecisionList.Whole(8_000);
        edits = edits.WithLooks(edits.Looks.WithMark(new PictureMark(Guid.NewGuid(), MarkShape.Box, new PictureRect(0.8, 0.4, 0.1, 0.1), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium, new TimeRange(3_000, 5_000))));

        edits = edits.WithLooks(edits.Looks.WithMark(new PictureMark(Guid.NewGuid(), MarkShape.Box, new PictureRect(0.1, 0.4, 0.1, 0.1), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium, new TimeRange(500, 3_000))));

        edits = edits.WithLooks(edits.Looks.WithMark(new PictureMark(Guid.NewGuid(), MarkShape.Box, new PictureRect(0.1, 0.4, 0.1, 0.1), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium, new TimeRange(500, 3_000))));

        var track = Reframe.FocusTrack(edits);
        var travel = ValueAt(track, 4_500) - ValueAt(track, 1_500);
        double StepAt(long ms) => ValueAt(track, ms + 100) - ValueAt(track, ms);

        Assert.True(travel > 0.2, $"{travel}");
        Assert.True(StepAt(2_400) < StepAt(2_950) * 0.6, $"starts {StepAt(2_400)} vs middle {StepAt(2_950)}");
        Assert.True(StepAt(3_500) < StepAt(2_950) * 0.6, $"ends {StepAt(3_500)} vs middle {StepAt(2_950)}");
    }

    [Fact]
    public void FocusTrack_ToAMarkAtTheEdge_EasesToWhereTheWindowCanReach()
    {
        var edits = EditDecisionList.Whole(8_000);
        edits = edits.WithLooks(edits.Looks.WithMark(new PictureMark(Guid.NewGuid(), MarkShape.Box, new PictureRect(0.6, 0.4, 0.1, 0.1), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium, new TimeRange(500, 3_000))));
        edits = edits.WithLooks(edits.Looks.WithMark(new PictureMark(Guid.NewGuid(), MarkShape.Box, new PictureRect(0.0, 0.9, 0.04, 0.05), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium, new TimeRange(3_000, 6_000))));

        var track = Reframe.FocusTrack(edits, WINDOW_SHARE);
        double StepAt(long ms) => ValueAt(track, ms) - ValueAt(track, ms + 100);

        Assert.Equal(WINDOW_SHARE / 2, ValueAt(track, 5_000), 3);
        Assert.True(StepAt(3_500) < StepAt(2_950) * 0.6, $"arrives {StepAt(3_500)} vs middle {StepAt(2_950)}");
    }

    [Fact]
    public async Task TallSave_WithFilledFrame_HasPhoneSizedWordsAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "black.mp4");
            var run = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                FfmpegProcess.Quiet(
                    "-y", "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"color=black:size={WIDTH}x{HEIGHT}:rate=30"),
                    "-t", SECONDS.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", source),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(run.Succeeded, run.StderrTail);

            var edits = EditDecisionList.Whole(SECONDS * 1_000);
            edits = edits.WithLooks(edits.Looks
                .WithCaption(new Caption(Guid.NewGuid(), "Hello", CaptionPlacement.Bottom, CaptionSize.Large, new TimeRange(0, SECONDS * 1_000), Card: CaptionCard.Subtitle))
                .WithMark(new PictureMark(Guid.NewGuid(), MarkShape.Box, new PictureRect(0.7, 0.3, 0.2, 0.2), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium, new TimeRange(0, SECONDS * 1_000))));
            var saved = Path.Combine(directory, "tall.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

            var result = await cutter.CutAsync(
                TestFfmpeg.Path, source, edits, new VideoSaveOptions(Shape: SaveShape.Tall, FillFrame: true), saved, null, CancellationToken.None);
            Assert.True(result.Succeeded, result.Detail);

            // One frame as grey: the words are the bright rows in the lower part, as tall as a phone's words, not a wide picture's shrunk.
            var raw = Path.Combine(directory, "frame.gray");
            var grab = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                FfmpegProcess.Quiet("-y", "-ss", "1", "-i", saved, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", raw),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(grab.Succeeded, grab.StderrTail);
            var pixels = await File.ReadAllBytesAsync(raw);
            Assert.Equal(1080 * 1920, pixels.Length);
            var bright = Enumerable.Range(1920 * 6 / 10, 1920 * 4 / 10).Where(row => Enumerable.Range(0, 1080).Any(x => pixels[(row * 1080) + x] > 200)).ToList();
            Assert.True(bright.Count > 0, "No words were seen.");
            Assert.True(bright[^1] - bright[0] >= 75, $"The words are only {bright[^1] - bright[0]} px tall.");
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    private static PictureRect AreaOf(CaptionCard card, CaptionPlacement placement, string second = "") =>
        PictureLooksPainter.CaptionArea(new Caption(Guid.Empty, "Some words", placement, CaptionSize.Medium, new TimeRange(0, 1), default, card, second), 1280, 720)!.Value;

    private static double ValueAt(IReadOnlyList<(long Ms, double X)> track, long ms)
    {
        for (var index = 0; index < track.Count - 1; index++)
        {
            if (ms < track[index + 1].Ms)
            {
                var (fromMs, fromX) = track[index];
                var (toMs, toX) = track[index + 1];
                return fromX + ((toX - fromX) * Math.Clamp((ms - fromMs) / (double)(toMs - fromMs), 0, 1));
            }
        }

        return track[^1].X;
    }
}
