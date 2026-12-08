using System.Globalization;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Title and end cards: big words filling the picture on a plain or blurred background. How their background comes and
/// goes, how the preview draws them, the save's filters, and a real save whose picture is the card's.
/// </summary>
public sealed class TitleCardTests
{
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int CLIP_SECONDS = 6;
    private const int BRIGHT = 230;

    [Fact]
    public void CardLevel_IsThereAtOnceAtTheEnds_AndFadesWhereItMeetsThePicture()
    {
        TimeRange opening = new(0, 3_000);
        Assert.Equal(1, PictureLooks.CardLevelAt(0, opening, 10_000));
        Assert.Equal(1, PictureLooks.CardLevelAt(2_000, opening, 10_000));
        Assert.Equal(0.5, PictureLooks.CardLevelAt(2_750, opening, 10_000), 3);

        TimeRange closing = new(7_000, 10_000);
        Assert.Equal(0.5, PictureLooks.CardLevelAt(7_250, closing, 10_000), 3);
        Assert.Equal(1, PictureLooks.CardLevelAt(9_999, closing, 10_000));

        // A short card fades over a quarter of itself.
        Assert.Equal(100, PictureLooks.CardFadeMs(new TimeRange(0, 400)));
    }

    [Fact]
    public void WithCaption_KeepsACardsSecondLine_AndDropsAPlainCaptions()
    {
        var card = new Caption(Guid.NewGuid(), " Hello ", CaptionPlacement.Bottom, CaptionSize.Small, new TimeRange(0, 1_000), default, CaptionCard.Solid, "  line\ntwo ");
        var plain = card with { Id = Guid.NewGuid(), Card = CaptionCard.None };

        var looks = PictureLooks.None.WithCaption(card).WithCaption(plain);

        Assert.Equal("line two", looks.Captions[0].Subtitle);
        Assert.Equal("Hello", looks.Captions[0].Text);
        Assert.Equal(string.Empty, looks.Captions[1].Subtitle);
    }

    [Fact]
    public void Painter_PlainCard_FillsThePictureDark_WithWhiteWordsInTheMiddle()
    {
        var card = Card(CaptionCard.Solid, "NotPad");
        using var painted = PictureLooksPainter.Apply(Make(BRIGHT), new PictureMoment(PictureLooks.None.WithCaption(card), 500, 1, ApplyCrop: true));

        Assert.True(Luma(painted, 2, 2) < 60, "a corner should be the card's dark background");
        Assert.True(MaxLumaAround(painted, HEIGHT / 2) > 200, "the title's words should be white in the middle");
        var area = PictureLooksPainter.CaptionArea(card, WIDTH, HEIGHT)!.Value;
        Assert.InRange(area.Y + (area.Height / 2), 0.4, 0.6);
    }

    [Fact]
    public void Painter_BlurredCard_SoftensAndDarkensThePicture_AndFadesWithItsLevel()
    {
        var card = Card(CaptionCard.Blurred, "Hi");
        var looks = PictureLooks.None.WithCaption(card);
        using var blurred = PictureLooksPainter.Apply(Checkerboard(), new PictureMoment(looks, 500, 1, ApplyCrop: true));

        // A sharp black and white board, blurred, is grey everywhere away from the words.
        var (a, b) = (Luma(blurred, 10, 10), Luma(blurred, 11, 10));
        Assert.True(Math.Abs(a - b) < 30, $"blurred neighbours should be alike: {a} and {b}");
        Assert.True(a < 110, "the blurred picture should be darkened");

        using var halfway = PictureLooksPainter.Apply(
            Make(BRIGHT), new PictureMoment(looks, 500, 1, ApplyCrop: true, CardLevels: _ => 0.5));
        using var full = PictureLooksPainter.Apply(Make(BRIGHT), new PictureMoment(looks, 500, 1, ApplyCrop: true));
        Assert.True(Luma(halfway, 2, 2) > Luma(full, 2, 2) + 30, "half a background should be lighter than all of it");
    }

    [Fact]
    public void Painter_Headline_IsAPanelWithABarAtTheLowerLeft_OverThePictureLeftAsItIs()
    {
        var headline = new Caption(
            Guid.NewGuid(), "Find anything", CaptionPlacement.Bottom, CaptionSize.Medium, new TimeRange(0, 1_000), default, CaptionCard.Headline, "Ctrl+P jumps to any note");
        var looks = PictureLooks.None.WithCaption(headline);
        Assert.Equal("Ctrl+P jumps to any note", looks.Captions[0].Subtitle);
        Assert.False(headline.IsCard);

        using var painted = PictureLooksPainter.Apply(Make(BRIGHT), new PictureMoment(looks, 500, 1, ApplyCrop: true));

        var area = PictureLooksPainter.CaptionArea(headline, WIDTH, HEIGHT)!.Value;
        Assert.True(area.X < 0.1 && area.Y > 0.5, $"the headline should sit at the lower left: {area}");
        var (barX, barY) = ((int)((area.X * WIDTH) + 1), (int)((area.Y + (area.Height / 2)) * HEIGHT));
        var at = (barY * painted.Stride) + (barX * 4);
        Assert.True(painted.Bgra[at] > 200 && painted.Bgra[at + 2] < 120, "the bar down its left side should be blue");
        Assert.True(Luma(painted, 2, 2) > 200, "the picture around it is untouched");
        Assert.True(Luma(painted, WIDTH - 3, HEIGHT - 3) > 200, "it is not a card");

        // A pop grows from the middle of the panel, not the middle of the picture.
        var (x, _) = PictureLooksPainter.MotionCentre(headline, WIDTH, HEIGHT);
        Assert.True(x < 0.5);
    }

    [Fact]
    public void SaveArguments_DrawTheBackground_UnderTheWords_FadingOnlyWhereItMeetsThePicture()
    {
        var edits = EditDecisionList.Whole(10_000);
        var opening = Card(CaptionCard.Solid, "Title") with { Shown = new TimeRange(0, 3_000) };
        var closing = Card(CaptionCard.Blurred, "End") with { Id = Guid.NewGuid(), Shown = new TimeRange(7_000, 10_000) };
        edits = edits.WithLooks(edits.Looks.WithCaption(opening).WithCaption(closing));

        var arguments = Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: false, "libx264", "out.mp4", null, HEIGHT, WIDTH, ["t.png", "e.png"], []);
        var graph = arguments[arguments.ToList().IndexOf("-filter_complex") + 1];

        Assert.Contains("split=2[kb0][ks0];[ks0]drawbox=x=0:y=0:w=iw:h=ih:color=0x242935:t=fill,vignette", graph, StringComparison.Ordinal);
        Assert.Contains("[ks1]boxblur=", graph, StringComparison.Ordinal);

        // The title starts the video, so it is there at once and only fades away; the end card only fades in.
        var title = graph[graph.IndexOf("[ks0]", StringComparison.Ordinal)..graph.IndexOf("[kz0]", StringComparison.Ordinal)];
        Assert.DoesNotContain("fade=t=in", title, StringComparison.Ordinal);
        Assert.Contains("fade=t=out:st=2.5:d=0.5:alpha=1", title, StringComparison.Ordinal);
        var end = graph[graph.IndexOf("[ks1]", StringComparison.Ordinal)..graph.IndexOf("[kz1]", StringComparison.Ordinal)];
        Assert.Contains("fade=t=in:st=7:d=0.5:alpha=1", end, StringComparison.Ordinal);
        Assert.DoesNotContain("fade=t=out", end, StringComparison.Ordinal);

        // Both backgrounds go down before either card's words.
        Assert.True(graph.IndexOf("[kz1]", StringComparison.Ordinal) < graph.IndexOf("[1:v]", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Save_TitleAndEndCards_PictureIsTheCardsAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "bright.mp4");
            var made = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                FfmpegProcess.Quiet(
                    "-y", "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"color=c=0xE6E6E6:size={WIDTH}x{HEIGHT}:rate=30"),
                    "-t", CLIP_SECONDS.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", source),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(made.Succeeded, made.StderrTail);

            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000);
            var opening = Card(CaptionCard.Solid, "NotPad") with { Shown = new TimeRange(0, 2_000), Motion = new LookMotion(LookAnimation.SlideUp, 300) };
            var closing = Card(CaptionCard.Blurred, "Thanks") with { Id = Guid.NewGuid(), Shown = new TimeRange(4_000, CLIP_SECONDS * 1_000) };
            edits = edits.WithLooks(edits.Looks.WithCaption(opening).WithCaption(closing));
            var saved = Path.Combine(directory, "saved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

            var result = await cutter.CutAsync(TestFfmpeg.Path, source, edits, new VideoSaveOptions(SaveQuality.Balanced), saved, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            var title = await GrabLumaAsync(saved, 1_000, directory);
            Assert.True(title[(2 * WIDTH) + 2] < 60, "the title card's corner should be dark");
            Assert.True(title.Skip((HEIGHT / 2) * WIDTH).Take(WIDTH * 10).Max() > 200, "the title's words should be white");
            var picture = await GrabLumaAsync(saved, 3_000, directory);
            Assert.True(picture[(2 * WIDTH) + 2] > 200, "between the cards the picture shows as it is");
            var end = await GrabLumaAsync(saved, 5_500, directory);
            Assert.InRange(end[(2 * WIDTH) + 2], 60, 160);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    private static Caption Card(CaptionCard card, string text) =>
        new(Guid.NewGuid(), text, CaptionPlacement.Middle, CaptionSize.Large, new TimeRange(0, 1_000), default, card, "the second line");

    private static async Task<byte[]> GrabLumaAsync(string path, long atMs, string directory)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".raw");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-ss", FfmpegProcess.Seconds(atMs), "-i", path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        var bytes = await File.ReadAllBytesAsync(raw);
        Assert.Equal(WIDTH * HEIGHT, bytes.Length);
        return bytes;
    }

    private static DecodedImage Checkerboard() => Make((x, y) => (x + y) % 2 == 0 ? 255 : 0);

    private static DecodedImage Make(int grey) => Make((_, _) => grey);

    private static DecodedImage Make(Func<int, int, int> grey)
    {
        var stride = WIDTH * 4;
        var buffer = DecodedImage.RentBuffer(stride * HEIGHT);
        for (var y = 0; y < HEIGHT; y++)
        {
            for (var x = 0; x < WIDTH; x++)
            {
                var at = (y * stride) + (x * 4);
                var value = (byte)grey(x, y);
                (buffer[at], buffer[at + 1], buffer[at + 2], buffer[at + 3]) = (value, value, value, 255);
            }
        }

        return new DecodedImage(WIDTH, HEIGHT, stride, buffer, stride * HEIGHT);
    }

    private static int Luma(DecodedImage image, int x, int y)
    {
        var at = (y * image.Stride) + (x * 4);
        return (image.Bgra[at] + image.Bgra[at + 1] + image.Bgra[at + 2]) / 3;
    }

    private static int MaxLumaAround(DecodedImage image, int row)
    {
        var brightest = 0;
        for (var y = row - 10; y < row + 10; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                brightest = Math.Max(brightest, Luma(image, x, y));
            }
        }

        return brightest;
    }
}
