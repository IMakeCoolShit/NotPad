using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// What the editor does to the picture: hidden areas, the crop, captions and fades, as data on the edit, as drawn on a
/// frame, as an ffmpeg graph, and baked into a .nxrec.
/// </summary>
/// <remarks>
/// The drawing tests use pictures with a known pattern (a fine checkerboard, a flat colour), so each assertion can say
/// what a blur, a cover, a caption or a fade must have done to which pixels. Real MP4 saves are in
/// <see cref="PictureLooksSaveTests"/>.
/// </remarks>
public sealed class PictureLooksTests
{
    private const int WIDTH = 160;
    private const int HEIGHT = 120;
    private const int FRAME_COUNT = 10;
    private const int FRAME_SPACING_MS = 200;
    private const int DURATION_MS = FRAME_COUNT * FRAME_SPACING_MS;
    private const int FLAT_BLUE = 200;
    private const int FLAT_GREEN = 120;
    private const int FLAT_RED = 60;

    private static readonly PictureRect _box = new(0.25, 0.25, 0.5, 0.5);

    [Fact]
    public void PictureRect_FromCorners_OrdersTheCorners_AndKeepsItInsideThePicture()
    {
        var rect = PictureRect.FromCorners(0.9, 1.4, -0.2, 0.5);

        Assert.Equal(0, rect.X, 6);
        Assert.Equal(0.5, rect.Y, 6);
        Assert.Equal(0.9, rect.Width, 6);
        Assert.Equal(0.5, rect.Height, 6);

        var speck = PictureRect.FromCorners(0.5, 0.5, 0.5, 0.5);
        Assert.Equal(PictureRect.MIN_SIDE, speck.Width, 6);
        Assert.Equal(PictureRect.MIN_SIDE, speck.Height, 6);
    }

    [Fact]
    public void PictureRect_FitRatio_IsTheLargestBoxOfThatShape_CentredInside()
    {
        // A 1600 x 900 picture, all of it: 1:1 is the middle 900 x 900.
        var square = PictureRect.Whole.FitRatio(1, 16d / 9);

        var (x, y, width, height) = square.ToPixels(1_600, 900, even: true);
        Assert.Equal((350, 0, 900, 900), (x, y, width, height));

        // 16:9 of a 4:3 picture is full width, shorter, centred.
        var wide = PictureRect.Whole.FitRatio(16d / 9, 4d / 3);
        Assert.Equal((0, 60, 640, 360), wide.ToPixels(640, 480, even: true));
    }

    [Fact]
    public void PictureRect_ToPixels_Even_RoundsEveryEdgeToEven_AndStaysInside()
    {
        var (x, y, width, height) = new PictureRect(0.101, 0.333, 0.5, 0.9).ToPixels(101, 99, even: true);

        Assert.True(x % 2 == 0 && y % 2 == 0 && width % 2 == 0 && height % 2 == 0, $"{x},{y},{width},{height}");
        Assert.True(x + width <= 101 && y + height <= 99);
        Assert.True(width >= 2 && height >= 2);
    }

    [Fact]
    public void Looks_RideAlongWithCutsSplitsAndMutes_CountAsChanges_AndWholeClearsThem()
    {
        var area = new HiddenArea(Guid.NewGuid(), _box, HideStyle.Blur, new TimeRange(0, DURATION_MS));
        var edits = EditDecisionList.Whole(DURATION_MS);
        Assert.False(edits.HasChanges);

        edits = edits.WithLooks(edits.Looks.WithHidden(area));
        Assert.True(edits.HasChanges);
        Assert.True(edits.IsUnchanged);

        var later = edits.Cut(400, 800).Split(1_200).Mute(1_400, 1_600).Join(1_200);
        Assert.Same(edits.Looks, later.Looks);
        Assert.True(later.Restore(400, 800).Looks.IsSame(edits.Looks));
        Assert.False(edits.IsSameEdit(EditDecisionList.Whole(DURATION_MS)));
        Assert.True(EditDecisionList.Whole(DURATION_MS).Looks.IsEmpty);
    }

    [Fact]
    public void Looks_ReplaceById_RemoveById_AndCompareByValue()
    {
        var id = Guid.NewGuid();
        var looks = PictureLooks.None
            .WithHidden(new HiddenArea(id, _box, HideStyle.Blur, new TimeRange(0, 500)))
            .WithHidden(new HiddenArea(id, _box, HideStyle.Solid, new TimeRange(0, 500)));

        Assert.Equal(HideStyle.Solid, Assert.Single(looks.Hidden).Style);
        Assert.True(looks.WithoutHidden(id).IsEmpty);

        var same = PictureLooks.None.WithHidden(new HiddenArea(id, _box, HideStyle.Solid, new TimeRange(0, 500)));
        Assert.True(looks.IsSame(same));
        Assert.False(looks.IsSame(same.WithFades(fadeIn: true, fadeOut: false)));
    }

    [Fact]
    public void Looks_WholePictureCrop_IsNoCrop()
    {
        Assert.Null(PictureLooks.None.WithCrop(PictureRect.Whole).Crop);
        Assert.True(PictureLooks.None.WithCrop(PictureRect.Whole).IsEmpty);
        Assert.NotNull(PictureLooks.None.WithCrop(_box).Crop);
    }

    [Fact]
    public void Caption_Words_AreOneLineTrimmedAndCapped_AndEmptyIsRefused()
    {
        Assert.Equal("Hello there world", PictureLooks.CleanCaption("  Hello\r\n there \tworld "));
        Assert.Equal(PictureLooks.MAX_CAPTION_LENGTH, PictureLooks.CleanCaption(new string('a', 500)).Length);

        var exception = Assert.Throws<RecordingEditException>(
            () => PictureLooks.None.WithCaption(new Caption(Guid.NewGuid(), "   ", CaptionPlacement.Bottom, CaptionSize.Medium, new TimeRange(0, 1))));
        Assert.Equal(PictureLooks.EMPTY_CAPTION_MESSAGE, exception.Message);

        var looks = PictureLooks.None.WithCaption(new Caption(Guid.NewGuid(), " Hi\n you ", CaptionPlacement.Top, CaptionSize.Large, new TimeRange(0, 1)));
        Assert.Equal("Hi you", Assert.Single(looks.Captions).Text);
    }

    [Fact]
    public void Fades_LastASecond_OrAThirdOfAShortResult()
    {
        var looks = PictureLooks.None.WithFades(fadeIn: true, fadeOut: true);

        Assert.Equal(1_000, PictureLooks.FadeLengthMs(10_000));
        Assert.Equal(300, PictureLooks.FadeLengthMs(900));
        Assert.Equal(0, looks.LevelAt(0, 10_000), 6);
        Assert.Equal(0.5, looks.LevelAt(500, 10_000), 6);
        Assert.Equal(1, looks.LevelAt(5_000, 10_000), 6);
        Assert.Equal(0.25, looks.LevelAt(9_750, 10_000), 6);
        Assert.Equal(1, looks.LevelAt(null, 10_000), 6);
        Assert.Equal(1, PictureLooks.None.LevelAt(0, 10_000), 6);
    }

    [Fact]
    public void InResult_MapsASourceSpanAcrossCuts_IntoResultTime()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(400, 800);

        Assert.Equal([new TimeRange(200, 800)], edits.InResult(new TimeRange(200, 1_200)));
        Assert.Empty(edits.InResult(new TimeRange(450, 750)));
        Assert.Equal([new TimeRange(400, 600)], edits.InResult(new TimeRange(600, 1_000)));
    }

    [Fact]
    public void Painter_Blur_SmoothsTheBoxAndLeavesTheRest()
    {
        using var image = Checkerboard();
        var before = Detail(image, Inner(_box));

        using var painted = PictureLooksPainter.Apply(image, Moment(PictureLooks.None.WithHidden(Hidden(HideStyle.Blur))));

        Assert.True(Detail(painted, Inner(_box)) < before * 0.25, $"Detail in the box went from {before} to {Detail(painted, Inner(_box))}.");
        Assert.Equal(before, Detail(painted, (0, 0, 30, 20)), 3);
    }

    [Fact]
    public void Painter_Solid_CoversTheBoxInBlack()
    {
        using var image = Flat();

        using var painted = PictureLooksPainter.Apply(image, Moment(PictureLooks.None.WithHidden(Hidden(HideStyle.Solid))));

        Assert.Equal((0, 0, 0), Pixel(painted, WIDTH / 2, HEIGHT / 2));
        Assert.Equal((FLAT_BLUE, FLAT_GREEN, FLAT_RED), Pixel(painted, 5, 5));
    }

    [Fact]
    public void Painter_HiddenArea_OnlyWhileItShows()
    {
        using var image = Flat();
        var looks = PictureLooks.None.WithHidden(Hidden(HideStyle.Solid) with { Shown = new TimeRange(500, 1_000) });

        using var painted = PictureLooksPainter.Apply(image, new PictureMoment(looks, 1_000, 1, ApplyCrop: true));

        Assert.Equal((FLAT_BLUE, FLAT_GREEN, FLAT_RED), Pixel(painted, WIDTH / 2, HEIGHT / 2));
    }

    [Fact]
    public void Painter_Crop_KeepsOnlyThatPart_ButNotInCropMode()
    {
        using var image = Checkerboard();
        var crop = new PictureRect(0.5, 0, 0.5, 0.5);
        var expected = Pixel(image, (WIDTH / 2) + 3, 3);

        using var cropped = PictureLooksPainter.Apply(image, Moment(PictureLooks.None.WithCrop(crop)));

        Assert.Equal((WIDTH / 2, HEIGHT / 2), (cropped.Width, cropped.Height));
        Assert.Equal(expected, Pixel(cropped, 3, 3));

        using var whole = Checkerboard();
        using var uncropped = PictureLooksPainter.Apply(whole, new PictureMoment(PictureLooks.None.WithCrop(crop), 0, 1, ApplyCrop: false));
        Assert.Equal((WIDTH, HEIGHT), (uncropped.Width, uncropped.Height));
    }

    [Fact]
    public void Painter_Caption_DrawsWhiteWordsOnADarkBox_AtTheBottom()
    {
        using var image = Flat();
        var looks = PictureLooks.None.WithCaption(Caption("Hello", CaptionPlacement.Bottom, CaptionSize.Large));

        using var painted = PictureLooksPainter.Apply(image, Moment(looks));

        Assert.True(CountBright(painted, 0, HEIGHT * 2 / 3, WIDTH, HEIGHT) > 20, "White words in the bottom third.");
        Assert.Equal(0, CountBright(painted, 0, 0, WIDTH, HEIGHT / 2));

        // Beside the words, inside the box, the picture is darkened.
        var darkest = Enumerable.Range(HEIGHT * 2 / 3, HEIGHT / 3).Min(y => Brightness(painted, WIDTH / 2, y));
        Assert.True(darkest < Brightness((FLAT_BLUE, FLAT_GREEN, FLAT_RED)) * 0.6, $"The darkest under the words is {darkest}.");
    }

    [Fact]
    public void Painter_Caption_TooLong_IsMadeSmallerToFit()
    {
        using var image = Flat();
        var looks = PictureLooks.None.WithCaption(Caption(new string('W', 100), CaptionPlacement.Middle, CaptionSize.Large));

        using var painted = PictureLooksPainter.Apply(image, Moment(looks));

        // The edges stay the picture's own: the words were shrunk, not drawn off the side.
        Assert.Equal((FLAT_BLUE, FLAT_GREEN, FLAT_RED), Pixel(painted, 2, HEIGHT / 2));
        Assert.Equal((FLAT_BLUE, FLAT_GREEN, FLAT_RED), Pixel(painted, WIDTH - 3, HEIGHT / 2));
    }

    [Fact]
    public void Painter_FadeLevel_DarkensTheWholePicture()
    {
        using var image = Flat();

        using var painted = PictureLooksPainter.Apply(image, new PictureMoment(PictureLooks.None.WithFades(true, false), 0, 0, ApplyCrop: true));

        Assert.Equal((0, 0, 0), Pixel(painted, 10, 10));
    }

    [Fact]
    public void Painter_NothingShowing_ReturnsThePictureUntouched()
    {
        using var image = Flat();

        var same = PictureLooksPainter.Apply(image, Moment(PictureLooks.None));

        Assert.Same(image, same);
    }

    [Fact]
    public void RenderCaptionPng_IsTransparentButForTheCaption()
    {
        var png = PictureLooksPainter.RenderCaptionPng(Caption("Hi", CaptionPlacement.Top, CaptionSize.Medium), WIDTH, HEIGHT);

        using var decoded = new SkiaImageCodec().Decode(png);
        Assert.Equal((WIDTH, HEIGHT), (decoded.Width, decoded.Height));
        Assert.Equal(0, decoded.Bgra[(HEIGHT - 2) * decoded.Stride + 3]);
        Assert.True(CountBright(decoded, 0, 0, WIDTH, HEIGHT / 3) > 5);
    }

    [Fact]
    public void RenderCaptionPng_EachLettering_DrawsTheWordsDifferently()
    {
        var pictures = Enum.GetValues<CaptionFont>()
            .Select(font => Caption("Hello Wild", CaptionPlacement.Middle, CaptionSize.Large) with { Font = font })
            .Select(caption => Convert.ToBase64String(PictureLooksPainter.RenderCaptionPng(caption, WIDTH, HEIGHT)))
            .ToList();

        Assert.Equal(pictures.Count, pictures.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void BuildArguments_Blur_CropsBlursAndLaysTheBoxBack_WhileItShowsInResultTime()
    {
        // On the timeline at 1–2.5 s, over the cut: it runs on over the join.
        var area = new HiddenArea(Guid.NewGuid(), new PictureRect(0.1, 0.2, 0.3, 0.4), HideStyle.Blur, new TimeRange(1_000, 2_500));
        var edits = EditDecisionList.Whole(6_000).Cut(1_500, 2_000);
        edits = edits.WithLooks(edits.Looks.WithHidden(area));

        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, false, FfmpegArgumentsBuilder.LIBX264, "out", null, 240, 320));

        Assert.Contains("[vc]split=2[hb0][hs0];[hs0]crop=96:96:32:48,boxblur=", graph, StringComparison.Ordinal);
        Assert.Contains("[hb0][hz0]overlay=32:48:enable='between(t,1,2.5)'[p0]", graph, StringComparison.Ordinal);
        Assert.Contains(";[p0]" + FfmpegArgumentsBuilder.EVEN_DIMENSIONS_FILTER + "[v]", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildArguments_Solid_IsADrawbox_AndPastTheVideosEndThePictureGoesOnBlack()
    {
        var edits = EditDecisionList.Whole(6_000).Cut(1_000, 2_000);
        edits = edits.WithLooks(edits.Looks
            .WithHidden(new HiddenArea(Guid.NewGuid(), new PictureRect(0, 0, 0.5, 0.5), HideStyle.Solid, new TimeRange(0, 5_500))));

        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, false, FfmpegArgumentsBuilder.LIBX264, "out", null, 240, 320));

        Assert.Contains("[vc]tpad=stop_mode=add:stop_duration=0.5:color=black[vt]", graph, StringComparison.Ordinal);
        Assert.Contains("[vt]drawbox=x=0:y=0:w=160:h=120:color=black:t=fill:enable='between(t,0,5.5)'[p0]", graph, StringComparison.Ordinal);
        Assert.DoesNotContain("boxblur", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildArguments_Crop_ThenCaptionsAsInputs_ThenFades_PictureAndSound()
    {
        var edits = EditDecisionList.Whole(6_000);
        edits = edits.WithLooks(edits.Looks
            .WithCrop(new PictureRect(0.5, 0.5, 0.5, 0.5))
            .WithCaption(Caption("Hi", CaptionPlacement.Bottom, CaptionSize.Medium) with { Shown = new TimeRange(1_000, 2_000) })
            .WithFades(fadeIn: true, fadeOut: true));

        var arguments = Mp4Cutter.BuildArguments(
            "in.mp4", edits, true, FfmpegArgumentsBuilder.LIBX264, "out", new VideoSaveOptions(Size: SaveSize.Hd720), 1_080, 1_920, ["cap0.png"]);
        var graph = GraphOf(arguments);

        Assert.Equal("cap0.png", arguments[arguments.ToList().IndexOf("cap0.png")]);
        Assert.True(arguments.ToList().IndexOf("cap0.png") < arguments.ToList().IndexOf("-filter_complex"));
        Assert.Contains("[vc]crop=960:540:960:540[p0]", graph, StringComparison.Ordinal);
        Assert.Contains("[p0][1:v]overlay=0:0:enable='between(t,1,2)'[p1]", graph, StringComparison.Ordinal);
        Assert.Contains("[p1]fade=t=in:st=0:d=1,fade=t=out:st=5:d=1[p2]", graph, StringComparison.Ordinal);
        Assert.Contains("concat=n=1:v=0:a=1[ac];[ac]afade=t=in:st=0:d=1,afade=t=out:st=5:d=1[a]", graph, StringComparison.Ordinal);

        // The cropped picture is 540 lines, under 720: nothing to scale down.
        Assert.DoesNotContain("scale=", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildArguments_NoLooks_IsTheSameGraphAsBefore()
    {
        var edits = EditDecisionList.Whole(6_000).Cut(2_000, 3_000);

        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, false, FfmpegArgumentsBuilder.LIBX264, "out", null, 240, 320));

        Assert.EndsWith("concat=n=2:v=1:a=0,settb=1/30,setpts=N,settb=AVTB[vc];[vc]" + FfmpegArgumentsBuilder.EVEN_DIMENSIONS_FILTER + "[v]", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void Nxrec_Crop_WritesTheSmallerPicture_FromThatPart()
    {
        using var source = OpenSource(Checkerboard);
        var crop = new PictureRect(0.5, 0.5, 0.5, 0.5);
        var edits = EditDecisionList.Whole(DURATION_MS);
        edits = edits.WithLooks(edits.Looks.WithCrop(crop));

        var (result, output) = Cut(source, edits);

        using (output)
        {
            Assert.Equal((WIDTH / 2, HEIGHT / 2), (result.Width, result.Height));
            Assert.Equal((WIDTH / 2, HEIGHT / 2), (output.Width, output.Height));
            using var frame = new SkiaImageCodec().Decode(output.ReadFramePayload(0));
            using var original = Checkerboard();
            Assert.Equal(Pixel(original, (WIDTH / 2) + 5, (HEIGHT / 2) + 5), Pixel(frame, 5, 5));
        }
    }

    [Fact]
    public void Nxrec_HiddenArea_CoversTheBox_FromItsStartToItsEnd()
    {
        // One frame for the whole recording: the box must still come and go on time.
        using var source = OpenSource(Flat, [0]);
        var edits = EditDecisionList.Whole(DURATION_MS);
        edits = edits.WithLooks(edits.Looks.WithHidden(Hidden(HideStyle.Solid) with { Shown = new TimeRange(500, 1_000) }));

        var (_, output) = Cut(source, edits);

        using (output)
        {
            Assert.Equal([0, 500, 1_000], output.Frames.Select(frame => frame.TimestampMs));
            Assert.Equal((FLAT_BLUE, FLAT_GREEN, FLAT_RED), CentreOf(output, 0));
            Assert.Equal((0, 0, 0), CentreOf(output, 1));
            Assert.Equal((FLAT_BLUE, FLAT_GREEN, FLAT_RED), CentreOf(output, 2));
        }
    }

    [Fact]
    public void Nxrec_Caption_ShowsOverItsTimelineTime_AfterACut()
    {
        using var source = OpenSource(Flat, [0]);
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(0, 400);
        edits = edits.WithLooks(edits.Looks.WithCaption(Caption("Hello", CaptionPlacement.Bottom, CaptionSize.Large) with { Shown = new TimeRange(200, 600) }));

        var (_, output) = Cut(source, edits);

        using (output)
        {
            // On the timeline at [200, 600): written again at each end.
            Assert.Equal([0, 200, 600], output.Frames.Select(frame => frame.TimestampMs));
            using var plain = new SkiaImageCodec().Decode(output.ReadFramePayload(0));
            using var captioned = new SkiaImageCodec().Decode(output.ReadFramePayload(1));
            Assert.Equal(0, CountBright(plain, 0, 0, WIDTH, HEIGHT));
            Assert.True(CountBright(captioned, 0, HEIGHT * 2 / 3, WIDTH, HEIGHT) > 20);
        }
    }

    [Fact]
    public void Nxrec_Fades_WriteTheStillPictureAgainThroughEachFade_FromAndToBlack()
    {
        using var source = OpenSource(Flat, [0]);
        var edits = EditDecisionList.Whole(DURATION_MS);
        edits = edits.WithLooks(edits.Looks.WithFades(fadeIn: true, fadeOut: true));

        var (result, output) = Cut(source, edits);

        using (output)
        {
            var fadeMs = PictureLooks.FadeLengthMs(DURATION_MS);
            Assert.True(result.FrameCount > fadeMs / NxrecCutter.FADE_STEP_MS, $"{result.FrameCount} frames.");
            Assert.Equal((0, 0, 0), CentreOf(output, 0));
            var middle = output.FindFrameIndexAt(DURATION_MS / 2);
            Assert.Equal((FLAT_BLUE, FLAT_GREEN, FLAT_RED), CentreOf(output, middle));
            Assert.True(Brightness(CentreOf(output, output.FrameCount - 1)) < 20, "The last picture is all but black.");
            Assert.Equal(DURATION_MS, output.DurationMs);
        }
    }

    private static PictureMoment Moment(PictureLooks looks) => new(looks, 100, 1, ApplyCrop: true);

    private static HiddenArea Hidden(HideStyle style) => new(Guid.NewGuid(), _box, style, new TimeRange(0, DURATION_MS));

    private static Caption Caption(string text, CaptionPlacement placement, CaptionSize size) =>
        new(Guid.NewGuid(), text, placement, size, new TimeRange(0, DURATION_MS));

    private static (int X, int Y, int Width, int Height) Inner(PictureRect rect)
    {
        var (x, y, width, height) = rect.ToPixels(WIDTH, HEIGHT, even: false);
        return (x + 4, y + 4, width - 8, height - 8);
    }

    private static DecodedImage Checkerboard() =>
        Make((x, y) => ((x + y) % 2 == 0) ? ((byte)255, (byte)255, (byte)255) : ((byte)0, (byte)0, (byte)0));

    private static DecodedImage Flat() => Make((_, _) => ((byte)FLAT_BLUE, (byte)FLAT_GREEN, (byte)FLAT_RED));

    private static DecodedImage Make(Func<int, int, (byte B, byte G, byte R)> colour)
    {
        var stride = WIDTH * 4;
        var buffer = DecodedImage.RentBuffer(stride * HEIGHT);
        for (var y = 0; y < HEIGHT; y++)
        {
            for (var x = 0; x < WIDTH; x++)
            {
                var (b, g, r) = colour(x, y);
                var at = (y * stride) + (x * 4);
                buffer[at] = b;
                buffer[at + 1] = g;
                buffer[at + 2] = r;
                buffer[at + 3] = 255;
            }
        }

        return new DecodedImage(WIDTH, HEIGHT, stride, buffer, stride * HEIGHT);
    }

    private static (int B, int G, int R) Pixel(DecodedImage image, int x, int y)
    {
        var at = (y * image.Stride) + (x * 4);
        return (image.Bgra[at], image.Bgra[at + 1], image.Bgra[at + 2]);
    }

    private static double Brightness((int B, int G, int R) pixel) => (pixel.B + pixel.G + pixel.R) / 3d;

    private static double Brightness(DecodedImage image, int x, int y) => Brightness(Pixel(image, x, y));

    /// <summary>How much neighbouring pixels differ, on average, in a box: high for a checkerboard, low once blurred.</summary>
    private static double Detail(DecodedImage image, (int X, int Y, int Width, int Height) box)
    {
        double total = 0;
        var count = 0;
        for (var y = box.Y; y < box.Y + box.Height; y++)
        {
            for (var x = box.X; x < box.X + box.Width - 1; x++)
            {
                total += Math.Abs(Brightness(image, x, y) - Brightness(image, x + 1, y));
                count++;
            }
        }

        return total / Math.Max(1, count);
    }

    private static int CountBright(DecodedImage image, int left, int top, int right, int bottom)
    {
        var count = 0;
        for (var y = top; y < bottom; y++)
        {
            for (var x = left; x < right; x++)
            {
                var (b, g, r) = Pixel(image, x, y);
                if (b > 230 && g > 230 && r > 230)
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static (int B, int G, int R) CentreOf(RecordingReader output, int frame)
    {
        using var decoded = new SkiaImageCodec().Decode(output.ReadFramePayload(frame));
        return Pixel(decoded, decoded.Width / 2, decoded.Height / 2);
    }

    [Fact]
    public void BuildArguments_PastTheVideosEnd_SoundGoesOnSilent_AndTheMusicRunsToTheNewEndAndFadesThere()
    {
        var edits = EditDecisionList.Whole(6_000).Cut(1_000, 2_000).WithMusic(new BackgroundMusic("C:/music.wav", "music.wav", 20_000));
        edits = edits.WithLooks(edits.Looks.WithCaption(Caption("Hi", CaptionPlacement.Bottom, CaptionSize.Medium) with { Shown = new TimeRange(4_000, 7_000) }));

        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, true, FfmpegArgumentsBuilder.LIBX264, "out", null, 240, 320, ["cap0.png"]));

        Assert.Equal((5_000L, 7_000L), (edits.VideoDurationMs, edits.ResultDurationMs));
        Assert.Contains("tpad=stop_mode=add:stop_duration=2:color=black[vt]", graph, StringComparison.Ordinal);
        Assert.Contains("apad=whole_dur=7", graph, StringComparison.Ordinal);
        Assert.Contains("atrim=end=7,", graph, StringComparison.Ordinal);
        Assert.Contains("afade=t=out:st=", graph, StringComparison.Ordinal);
    }

    private static string GraphOf(IReadOnlyList<string> arguments) => arguments[arguments.ToList().IndexOf("-filter_complex") + 1];

    /// <summary>A lossless (PNG) recording of the picture at each timestamp, every <see cref="FRAME_SPACING_MS"/> by default.</summary>
    private static RecordingReader OpenSource(Func<DecodedImage> picture, IReadOnlyList<int>? timestamps = null)
    {
        SkiaImageCodec codec = new();
        MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, WIDTH, HEIGHT, RecordingCodec.Png, DateTime.UtcNow, leaveOpen: true))
        {
            foreach (var timestamp in timestamps ?? [.. Enumerable.Range(0, FRAME_COUNT).Select(index => index * FRAME_SPACING_MS)])
            {
                using var image = picture();
                writer.WriteFrame(timestamp, codec.EncodePng(image.Bgra.AsSpan(0, image.PixelByteLength), WIDTH, HEIGHT, image.Stride, 0));
            }

            writer.Complete(DURATION_MS);
        }

        stream.Position = 0;
        return RecordingReader.Open(stream);
    }

    private static (NxrecCutResult Result, RecordingReader Output) Cut(RecordingReader source, EditDecisionList edits)
    {
        MemoryStream destination = new();
        var result = NxrecCutter.Cut(source, edits, destination, null, CancellationToken.None);
        destination.Position = 0;
        return (result, RecordingReader.Open(destination));
    }
}
