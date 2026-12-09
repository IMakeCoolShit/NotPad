using NotPad.Core.Imaging;
using NotPad.Core.Recording.Editing;
using SkiaSharp;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// A caption's outline and shadow, chosen on their own: an older caption looks as it did, a shadow darkens the picture
/// under the words, and the preview draws exactly what the save lays over the video.
/// </summary>
public sealed class CaptionEdgeTests
{
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int BRIGHT = 230;
    private const long AT_MS = 500;

    [Fact]
    public void Shadow_UnchosenFollowsTheStyle_AndChosenOverridesIt()
    {
        Assert.False(Words().CastsShadow);
        Assert.True((Words() with { Outlined = true }).CastsShadow);
        Assert.True((Words() with { Card = CaptionCard.Statement }).CastsShadow);
        Assert.False((Words() with { Card = CaptionCard.LowerThird }).CastsShadow);
        Assert.True((Words() with { Shadow = true }).CastsShadow);
        Assert.False((Words() with { Outlined = true, Shadow = false }).CastsShadow);
        Assert.True(Words().CanOutline);
        Assert.False((Words() with { Card = CaptionCard.Subtitle }).CanOutline);
    }

    [Fact]
    public void OlderCaption_WithoutAChosenShadow_DrawsAsBefore()
    {
        var outlined = Words() with { Outlined = true };
        Assert.Equal(PictureLooksPainter.RenderCaptionPng(outlined with { Shadow = true }, WIDTH, HEIGHT), PictureLooksPainter.RenderCaptionPng(outlined, WIDTH, HEIGHT));
        Assert.Equal(PictureLooksPainter.RenderCaptionPng(Words() with { Shadow = false }, WIDTH, HEIGHT), PictureLooksPainter.RenderCaptionPng(Words(), WIDTH, HEIGHT));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Shadow_DarkensThePictureUnderTheWords_InThePreviewAndTheSaveAlike(bool outlined)
    {
        var plain = Words() with { Outlined = outlined, Shadow = false };
        var shadowed = plain with { Shadow = true };
        using var previewPlain = Preview(plain);
        using var previewShadowed = Preview(shadowed);
        var (darkPlain, darkShadowed) = (Darkness(previewPlain), Darkness(previewShadowed));
        Assert.True(darkShadowed > darkPlain * 1.05, $"{darkShadowed} vs {darkPlain}");

        // The save lays the caption's picture over the video: over the same flat picture it must look as the preview does.
        foreach (var caption in new[] { plain, shadowed, plain with { Outlined = !outlined } })
        {
            using var preview = Preview(caption);
            using var overlay = SKBitmap.Decode(PictureLooksPainter.RenderCaptionPng(caption, WIDTH, HEIGHT));
            var worst = 0;
            for (var y = 0; y < HEIGHT; y += 2)
            {
                for (var column = 0; column < WIDTH; column += 2)
                {
                    var pixel = overlay.GetPixel(column, y);
                    var saved = ((pixel.Red * pixel.Alpha) + (BRIGHT * (255 - pixel.Alpha))) / 255;
                    worst = Math.Max(worst, Math.Abs(saved - Red(preview, column, y)));
                }
            }

            Assert.True(worst <= 3, $"The preview differs from the save by {worst} somewhere ({caption}).");
        }
    }

    private static Caption Words() =>
        new(Guid.Parse("6c1f6c35-38c4-4e43-a4c8-7d38d8f8f001"), "Ship it", CaptionPlacement.Middle, CaptionSize.Large, new TimeRange(0, 1_000));

    private static DecodedImage Preview(Caption caption) =>
        PictureLooksPainter.Apply(Flat(), new PictureMoment(PictureLooks.None.WithCaption(caption), AT_MS, 1, ApplyCrop: true));

    private static DecodedImage Flat()
    {
        var stride = WIDTH * 4;
        var buffer = DecodedImage.RentBuffer(stride * HEIGHT);
        for (var at = 0; at < stride * HEIGHT; at += 4)
        {
            (buffer[at], buffer[at + 1], buffer[at + 2], buffer[at + 3]) = (BRIGHT, BRIGHT, BRIGHT, 255);
        }

        return new DecodedImage(WIDTH, HEIGHT, stride, buffer, stride * HEIGHT);
    }

    private static int Red(DecodedImage image, int x, int y) => image.Bgra[(y * image.Stride) + (x * 4) + 2];

    /// <summary>How much darker than the flat picture the whole frame is: the words' edges and shadow together.</summary>
    private static long Darkness(DecodedImage image)
    {
        long sum = 0;
        for (var y = 0; y < HEIGHT; y++)
        {
            for (var x = 0; x < WIDTH; x++)
            {
                var at = (y * image.Stride) + (x * 4);
                sum += Math.Max(0, BRIGHT - ((image.Bgra[at] + image.Bgra[at + 1] + image.Bgra[at + 2]) / 3));
            }
        }

        return sum;
    }
}
