using NotPad.Core.Imaging;
using SkiaSharp;

namespace NotPad.Core.Recording.Editing;

/// <summary>What is done to the picture at one moment: the looks, when, how faded, and whether the crop is applied.</summary>
/// <param name="Looks">The edit's looks.</param>
/// <param name="SourceMs">The moment, in source time: which hidden areas and captions show.</param>
/// <param name="Level">How much of the picture shows: 1 in full, 0 black (a fade).</param>
/// <param name="ApplyCrop">
/// True to cut the picture down to the crop, as saved; false to keep all of it (the editor's crop mode), with the
/// captions placed on the cropped part.
/// </param>
internal readonly record struct PictureMoment(PictureLooks Looks, long SourceMs, double Level, bool ApplyCrop);

/// <summary>
/// Draws the looks onto pictures with SkiaSharp: hidden areas blurred or covered, captions, fades, the crop. The
/// editor's preview and a .nxrec save draw with this, and an MP4 save overlays its captions, so all three agree.
/// </summary>
/// <remarks>
/// Works on BGRA32 surfaces, which every decode in the app produces. Hidden areas are drawn before the crop, in the
/// source picture's fractions; captions and the fade after it, on the picture as it will be seen. Every method is
/// synchronous and CPU bound.
/// </remarks>
internal static class PictureLooksPainter
{
    /// <summary>How strong a blur is against the picture's height: past reading for screen text at any size.</summary>
    private const float BLUR_SIGMA_PER_HEIGHT = 1f / 60;
    private const float MIN_BLUR_SIGMA = 3;

    private const float CAPTION_MARGIN = 0.05f;
    private const float CAPTION_MAX_WIDTH = 0.9f;
    private const float CAPTION_PAD_X = 0.5f;
    private const float CAPTION_PAD_Y = 0.28f;
    private const float CAPTION_CORNER = 0.3f;
    private const float MIN_CAPTION_PIXELS = 8;
    private const float SMALL_CAPTION = 0.045f;
    private const float MEDIUM_CAPTION = 0.065f;
    private const float LARGE_CAPTION = 0.095f;
    private const byte CAPTION_BOX_ALPHA = 0xB4;
    private const int BGRA_BYTES_PER_PIXEL = 4;
    private const string ELLIPSIS = "…";

    private static readonly SKColor _captionBox = new(0, 0, 0, CAPTION_BOX_ALPHA);
    private static readonly Lazy<SKTypeface> _captionTypeface =
        new(() => SKTypeface.FromFamilyName(null, SKFontStyle.Bold) ?? SKTypeface.Default);

    /// <summary>True when <paramref name="moment"/> changes the picture at all; if not, it can be shown as it is.</summary>
    public static bool Changes(PictureMoment moment) =>
        moment.Level < 1
        || (moment.ApplyCrop && moment.Looks.Crop != null)
        || moment.Looks.HiddenAt(moment.SourceMs).Any()
        || moment.Looks.CaptionsAt(moment.SourceMs).Any();

    /// <summary>The picture's size once cropped as <paramref name="looks"/> says (unchanged without a crop).</summary>
    public static (int Width, int Height) CroppedSize(int width, int height, PictureLooks looks, bool even)
    {
        if (looks.Crop is not { } crop)
        {
            return (width, height);
        }

        var (_, _, croppedWidth, croppedHeight) = crop.ToPixels(width, height, even);
        return (croppedWidth, croppedHeight);
    }

    /// <summary>
    /// The picture as <paramref name="moment"/> shows it: <paramref name="image"/> itself, drawn on, or (when cropped)
    /// a new, smaller image, in which case <paramref name="image"/> has been disposed. Dispose what is returned.
    /// </summary>
    public static DecodedImage Apply(DecodedImage image, PictureMoment moment)
    {
        if (!Changes(moment))
        {
            return image;
        }

        PaintHidden(image.Bgra, image.Width, image.Height, image.Stride, moment);
        if (!moment.ApplyCrop || moment.Looks.Crop is not { } crop)
        {
            PaintOver(image.Bgra, image.Width, image.Height, image.Stride, moment, FrameOf(image.Width, image.Height, moment));
            return image;
        }

        var (x, y, width, height) = crop.ToPixels(image.Width, image.Height, even: false);
        var stride = width * BGRA_BYTES_PER_PIXEL;
        var buffer = DecodedImage.RentBuffer(stride * height);
        DecodedImage cropped;
        try
        {
            CopyRegion(image.Bgra, image.Stride, x, y, width, height, buffer, stride);
            cropped = new DecodedImage(width, height, stride, buffer, stride * height);
        }
        catch
        {
            DecodedImage.ReturnBuffer(buffer);
            throw;
        }

        image.Dispose();
        PaintOver(cropped.Bgra, width, height, stride, moment, new SKRectI(0, 0, width, height));
        return cropped;
    }

    /// <summary>
    /// Draws <paramref name="moment"/> onto a tightly packed BGRA frame (a streamed preview picture). Without a crop the
    /// frame itself is drawn on and returned; with one, the cropped picture is written to <paramref name="cropBuffer"/>
    /// (grown when too small) and that is returned with its size.
    /// </summary>
    public static (byte[] Pixels, int Width, int Height) Apply(byte[] pixels, int width, int height, PictureMoment moment, ref byte[]? cropBuffer)
    {
        if (!Changes(moment))
        {
            return (pixels, width, height);
        }

        var stride = width * BGRA_BYTES_PER_PIXEL;
        PaintHidden(pixels, width, height, stride, moment);
        if (!moment.ApplyCrop || moment.Looks.Crop is not { } crop)
        {
            PaintOver(pixels, width, height, stride, moment, FrameOf(width, height, moment));
            return (pixels, width, height);
        }

        var (x, y, croppedWidth, croppedHeight) = crop.ToPixels(width, height, even: false);
        var croppedStride = croppedWidth * BGRA_BYTES_PER_PIXEL;
        if (cropBuffer == null || cropBuffer.Length < croppedStride * croppedHeight)
        {
            cropBuffer = new byte[croppedStride * croppedHeight];
        }

        CopyRegion(pixels, stride, x, y, croppedWidth, croppedHeight, cropBuffer, croppedStride);
        PaintOver(cropBuffer, croppedWidth, croppedHeight, croppedStride, moment, new SKRectI(0, 0, croppedWidth, croppedHeight));
        return (cropBuffer, croppedWidth, croppedHeight);
    }

    /// <summary>
    /// A transparent <paramref name="width"/> by <paramref name="height"/> PNG with <paramref name="caption"/> drawn on it,
    /// for ffmpeg to lay over a video: the same words, box and place as the preview shows.
    /// </summary>
    public static byte[] RenderCaptionPng(Caption caption, int width, int height)
    {
        SKImageInfo info = new(Math.Max(1, width), Math.Max(1, height), SKColorType.Bgra8888, SKAlphaType.Premul);
        using SKBitmap bitmap = new(info);
        using (SKCanvas canvas = new(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            DrawCaption(canvas, new SKRectI(0, 0, info.Width, info.Height), caption);
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Blurs or covers the hidden areas showing at the moment, in place.</summary>
    private static unsafe void PaintHidden(byte[] bgra, int width, int height, int stride, PictureMoment moment)
    {
        var areas = moment.Looks.HiddenAt(moment.SourceMs).ToList();
        if (areas.Count == 0)
        {
            return;
        }

        fixed (byte* pixels = bgra)
        {
            using var bitmap = Install(pixels, width, height, stride);
            using SKCanvas canvas = new(bitmap);
            var sigma = Math.Max(MIN_BLUR_SIGMA, height * BLUR_SIGMA_PER_HEIGHT);
            foreach (var area in areas)
            {
                var (x, y, boxWidth, boxHeight) = area.Area.ToPixels(width, height, even: false);
                var box = SKRect.Create(x, y, boxWidth, boxHeight);
                if (area.Style == HideStyle.Solid)
                {
                    using SKPaint solid = new() { Color = SKColors.Black, IsAntialias = false };
                    canvas.DrawRect(box, solid);
                    continue;
                }

                // A copy of the box alone, blurred with its own edges repeated: nothing from outside leaks in, and
                // nothing of the hidden words survives at the box's edges.
                using SKBitmap region = new();
                if (!bitmap.ExtractSubset(region, SKRectI.Create(x, y, boxWidth, boxHeight)))
                {
                    continue;
                }

                using var copy = SKImage.FromPixelCopy(region.Info, region.GetPixels(), region.RowBytes);
                using var blur = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp);
                using SKPaint paint = new() { ImageFilter = blur };
                canvas.Save();
                canvas.ClipRect(box);
                canvas.DrawImage(copy, x, y, paint);
                canvas.Restore();
            }
        }
    }

    /// <summary>Draws the captions showing at the moment, then the fade, inside <paramref name="frame"/>.</summary>
    private static unsafe void PaintOver(byte[] bgra, int width, int height, int stride, PictureMoment moment, SKRectI frame)
    {
        var captions = moment.Looks.CaptionsAt(moment.SourceMs).ToList();
        if (captions.Count == 0 && moment.Level >= 1)
        {
            return;
        }

        fixed (byte* pixels = bgra)
        {
            using var bitmap = Install(pixels, width, height, stride);
            using SKCanvas canvas = new(bitmap);
            foreach (var caption in captions)
            {
                DrawCaption(canvas, frame, caption);
            }

            if (moment.Level < 1)
            {
                var alpha = (byte)Math.Round((1 - Math.Clamp(moment.Level, 0, 1)) * byte.MaxValue);
                using SKPaint veil = new() { Color = new SKColor(0, 0, 0, alpha) };
                canvas.DrawRect(SKRect.Create(0, 0, width, height), veil);
            }
        }
    }

    /// <summary>
    /// Where <paramref name="caption"/>'s box falls on a <paramref name="frameWidth"/> by <paramref name="frameHeight"/>
    /// picture, as fractions of it, so the editor can find it under the pointer; null when it has no words.
    /// </summary>
    public static PictureRect? CaptionArea(Caption caption, int frameWidth, int frameHeight)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || Layout(caption, new SKRectI(0, 0, frameWidth, frameHeight)) is not { } layout)
        {
            return null;
        }

        using (layout.Font)
        {
            var box = layout.Box;
            return new PictureRect(box.Left / frameWidth, box.Top / frameHeight, box.Width / frameWidth, box.Height / frameHeight);
        }
    }

    /// <summary>One caption: white words on a dark rounded box, centred across the frame at its place.</summary>
    private static void DrawCaption(SKCanvas canvas, SKRectI frame, Caption caption)
    {
        if (Layout(caption, frame) is not { } layout)
        {
            return;
        }

        using var font = layout.Font;
        var corner = font.Size * CAPTION_CORNER;
        using SKPaint box = new() { Color = _captionBox, IsAntialias = true };
        canvas.DrawRoundRect(layout.Box, corner, corner, box);
        using SKPaint words = new() { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText(layout.Text, layout.Origin.X, layout.Origin.Y, SKTextAlign.Left, font, words);
    }

    /// <summary>
    /// A caption's words, size and box on <paramref name="frame"/>: shrunk to fit across it, and cut short with an
    /// ellipsis past that. The caller disposes the font. Null when there is nothing to draw.
    /// </summary>
    private static CaptionLayout? Layout(Caption caption, SKRectI frame)
    {
        var text = PictureLooks.CleanCaption(caption.Text);
        if (text.Length == 0 || frame.Width <= 0 || frame.Height <= 0)
        {
            return null;
        }

        var wanted = Math.Max(MIN_CAPTION_PIXELS, frame.Height * SizeOf(caption.Size));
        SKFont font = new(_captionTypeface.Value, wanted) { Subpixel = true, Edging = SKFontEdging.Antialias };
        var textWidth = font.MeasureText(text);
        var room = (frame.Width * CAPTION_MAX_WIDTH) - (2 * wanted * CAPTION_PAD_X);
        if (textWidth > room && textWidth > 0)
        {
            // Too long for one line at this size: smaller words rather than words off the picture.
            font.Size = Math.Max(MIN_CAPTION_PIXELS, wanted * Math.Max(0.1f, room / textWidth));
            textWidth = font.MeasureText(text);
            room = (frame.Width * CAPTION_MAX_WIDTH) - (2 * font.Size * CAPTION_PAD_X);

            // Still too long at the smallest readable size: the end gives way to an ellipsis.
            while (textWidth > room && text.Length > 1)
            {
                text = text[..^2].TrimEnd() + ELLIPSIS;
                textWidth = font.MeasureText(text);
            }
        }

        var size = font.Size;
        var metrics = font.Metrics;
        var padX = size * CAPTION_PAD_X;
        var padY = size * CAPTION_PAD_Y;
        var boxWidth = textWidth + (2 * padX);
        var boxHeight = metrics.Descent - metrics.Ascent + (2 * padY);
        var margin = frame.Height * CAPTION_MARGIN;
        var left = frame.Left + ((frame.Width - boxWidth) / 2);
        var top = caption.Placement switch
        {
            CaptionPlacement.Top => frame.Top + margin,
            CaptionPlacement.Middle => frame.Top + ((frame.Height - boxHeight) / 2),
            _ => frame.Bottom - margin - boxHeight
        };

        return new CaptionLayout(text, font, SKRect.Create(left, top, boxWidth, boxHeight), new SKPoint(left + padX, top + padY - metrics.Ascent));
    }

    private static float SizeOf(CaptionSize size) => size switch
    {
        CaptionSize.Small => SMALL_CAPTION,
        CaptionSize.Large => LARGE_CAPTION,
        _ => MEDIUM_CAPTION
    };

    /// <summary>Where captions go on an uncropped picture: the crop's part of it when there is one, else all of it.</summary>
    private static SKRectI FrameOf(int width, int height, PictureMoment moment)
    {
        if (moment.Looks.Crop is not { } crop)
        {
            return new SKRectI(0, 0, width, height);
        }

        var (x, y, croppedWidth, croppedHeight) = crop.ToPixels(width, height, even: false);
        return SKRectI.Create(x, y, croppedWidth, croppedHeight);
    }

    private static unsafe SKBitmap Install(byte* pixels, int width, int height, int stride)
    {
        SKBitmap bitmap = new();
        if (!bitmap.InstallPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul), (nint)pixels, stride))
        {
            bitmap.Dispose();
            throw new ImageDecodeException($"Skia refused a {width}x{height} BGRA surface with stride {stride}.");
        }

        return bitmap;
    }

    /// <summary>A caption laid out on a frame: its words as drawn, their font, the box behind them and where they start.</summary>
    private sealed record CaptionLayout(string Text, SKFont Font, SKRect Box, SKPoint Origin);

    private static void CopyRegion(byte[] source, int sourceStride, int x, int y, int width, int height, byte[] target, int targetStride)
    {
        var rowBytes = width * BGRA_BYTES_PER_PIXEL;
        for (var row = 0; row < height; row++)
        {
            Buffer.BlockCopy(source, ((y + row) * sourceStride) + (x * BGRA_BYTES_PER_PIXEL), target, row * targetStride, rowBytes);
        }
    }
}
