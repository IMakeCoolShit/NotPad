using System.Collections.Concurrent;
using System.Globalization;
using NotPad.Core.Imaging;
using SkiaSharp;

namespace NotPad.Core.Recording.Editing;

/// <summary>What is done to the picture at one moment: the looks, when, how faded, and whether the crop is applied.</summary>
/// <param name="Looks">The edit's looks.</param>
/// <param name="ResultMs">
/// The moment, in timeline (result) time: which hidden areas, marks and captions show. A moment not in the result (a
/// cut part, seen while trimming) is -1, where none does.
/// </param>
/// <param name="Level">How much of the picture shows: 1 in full, 0 black (a fade).</param>
/// <param name="ApplyCrop">
/// True to cut the picture down to the crop, as saved; false to keep all of it (the editor's crop mode), with the
/// captions placed on the cropped part.
/// </param>
/// <param name="ZoomWindow">
/// The part of the frame a close-up fills it with at this moment, as fractions of the frame
/// (<see cref="PictureLooks.ZoomWindowAt"/>); null for none.
/// </param>
/// <param name="Poses">How each animated caption or mark shows at this moment, by id; null draws every one still.</param>
/// <param name="CardLevels">
/// How much of each card's background shows at this moment, by id (<see cref="PictureLooks.CardLevelAt"/>); null shows
/// every one in full.
/// </param>
/// <param name="Shape">
/// The shape a save makes the picture into (a phone's, a square), and how; null keeps the picture's own. Only with the
/// crop applied.
/// </param>
internal readonly record struct PictureMoment(
    PictureLooks Looks,
    long ResultMs,
    double Level,
    bool ApplyCrop,
    PictureRect? ZoomWindow = null,
    Func<Guid, LookPose>? Poses = null,
    Func<Guid, double>? CardLevels = null,
    PictureShape? Shape = null);

/// <summary>
/// A shape the picture is made into, as a save for it makes it: <paramref name="CanvasWidth"/> by
/// <paramref name="CanvasHeight"/> (only its proportions count), filled by a window across the picture whose middle is
/// at <paramref name="WindowX"/> (a share of the frame's width), or, when that is null, with the whole picture fitted
/// inside over a blurred, darkened copy of itself.
/// </summary>
/// <param name="Around">
/// Filling, keep the rest of the picture round the frame, darkened, so the frame can be seen against what it leaves
/// out while it is aimed: the frame itself is as saved.
/// </param>
internal readonly record struct PictureShape(int CanvasWidth, int CanvasHeight, double? WindowX, bool Around = false);

/// <summary>
/// Draws the looks onto pictures with SkiaSharp: hidden areas blurred or covered, the crop, marks, a close-up, captions
/// and fades. The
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

    /// <summary>The smallest side of a shaped picture, in pixels.</summary>
    private const int MIN_SHAPED_SIDE = 2;

    /// <summary>How dark the picture round an aimed frame is: there, but plainly not in the video.</summary>
    private const byte AROUND_SHADE_ALPHA = 0xB4;

    /// <summary>
    /// The blur behind a fitted picture: a save's box blur reaches a twentieth of the shape's short side, twice over,
    /// which spreads about as far as a Gaussian of 0.82 times that.
    /// </summary>
    private const float FIT_BLUR_DIVISOR = 20;
    private const float FIT_BLUR_SIGMA_PER_RADIUS = 0.82f;

    /// <summary>How much each colour counts towards brightness, for greying a picture.</summary>
    private const float LUMA_RED = 0.299f;
    private const float LUMA_GREEN = 0.587f;
    private const float LUMA_BLUE = 0.114f;
    private const string ELLIPSIS = "…";

    /// <summary>A card's words: the title and second line against the picture's height, and the gaps between them.</summary>
    private const float CARD_TITLE = 0.1f;
    private const float CARD_SUBTITLE = 0.042f;
    private const float CARD_MAX_WIDTH = 0.86f;
    private const float CARD_BAR_WIDTH = 0.06f;
    private const float CARD_BAR_HEIGHT = 0.008f;
    private const float CARD_GAP = 0.035f;
    private const float CARD_BLUR_PER_HEIGHT = 1f / 40;
    private const byte CARD_BLUR_SHADE_ALPHA = 0x8C;

    /// <summary>A headline: its words against a caption of its size, its second line against them, and its panel.</summary>
    private const float HEADLINE_SCALE = 1.15f;
    private const float HEADLINE_SUBTITLE = 0.5f;
    private const float HEADLINE_PAD_X = 0.55f;
    private const float HEADLINE_PAD_Y = 0.38f;
    private const float HEADLINE_LINE_GAP = 0.12f;
    private const float HEADLINE_CORNER = 0.16f;
    private const float HEADLINE_BAR = 0.16f;
    private const float HEADLINE_LEFT = 0.045f;
    private const float HEADLINE_MAX_WIDTH = 0.91f;
    private const float HEADLINE_TOP = 0.06f;
    private const float HEADLINE_BOTTOM = 0.09f;
    private const byte HEADLINE_PANEL_ALPHA = 0xDC;

    /// <summary>How thick a mark's lines are against the picture's height, and never thinner than two pixels.</summary>
    private const float THIN_MARK = 0.004f;
    private const float MEDIUM_MARK = 0.007f;
    private const float THICK_MARK = 0.012f;
    private const float MIN_MARK_PIXELS = 2;

    /// <summary>An arrow's head: how long against the line's thickness, and how wide it opens.</summary>
    private const float ARROW_HEAD_PER_THICKNESS = 4.5f;
    private const float MIN_ARROW_HEAD = 10;
    private const double ARROW_HEAD_ANGLE = Math.PI / 7;
    private const byte MARK_SHADOW_ALPHA = 0x70;

    /// <summary>The styled captions: a lower third's panels, a label's pill, outlined words, and their shadows.</summary>
    private const float LOWER_THIRD_PAD_X = 0.6f;
    private const float LOWER_THIRD_PAD_Y = 0.32f;
    private const float LOWER_THIRD_ROLE = 0.62f;
    private const float LOWER_THIRD_LEFT = 0.05f;
    private const float LOWER_THIRD_BOTTOM = 0.12f;
    private const float LOWER_THIRD_MAX_WIDTH = 0.8f;
    private const float LABEL_SCALE = 0.62f;
    private const float LABEL_PAD_X = 0.7f;
    private const float LABEL_PAD_Y = 0.35f;
    private const float SMALL_STATEMENT = 0.1f;
    private const float MEDIUM_STATEMENT = 0.135f;
    private const float LARGE_STATEMENT = 0.17f;
    private const float STATEMENT_SECOND = 0.4f;
    private const int STATEMENT_LINES = 3;
    private const int SUBTITLE_LINES = 2;
    private const float SUBTITLE_MARGIN = 0.07f;

    /// <summary>
    /// A phone's picture: words a fifth bigger, kept below the strip at its top and above the fifth at its bottom that
    /// Shorts, Reels and TikTok cover with their own words.
    /// </summary>
    private const float PORTRAIT_RATIO = 1.2f;
    private const float PORTRAIT_WORDS = 1.2f;
    private const float PORTRAIT_TOP = 0.09f;
    private const float PORTRAIT_BOTTOM = 0.21f;
    private const float LINE_SPACING = 1.08f;
    private const float OUTLINE_WIDTH = 0.14f;
    private const float SHRINK_STEP = 0.92f;
    private const float SHRINK_STEP_FINE = 0.98f;
    private const float SHADOW_OFFSET = 0.06f;
    private const float SHADOW_BLUR = 0.09f;
    private const double LIGHT_BACKGROUND = 160;

    private static readonly SKColor _outline = new(0x08, 0x09, 0x0C);
    private static readonly SKColor _shadow = new(0, 0, 0, 0xA0);
    private static readonly SKColor _darkWords = new(0x10, 0x12, 0x17);
    private static readonly SKColor _sampleTop = new(0x4A, 0x6A, 0x8C);
    private static readonly SKColor _sampleBottom = new(0x2A, 0x33, 0x45);

    private static readonly SKSamplingOptions _zoomSampling = new(SKFilterMode.Linear, SKMipmapMode.None);

    /// <summary>A picture fitted into a shape is scaled down smoothly, as a save's lanczos does.</summary>
    private static readonly SKSamplingOptions _fitSampling = new(SKCubicResampler.CatmullRom);

    /// <summary>
    /// The copy behind a fitted picture: a little greyer (saturation 0.9) and darker (brightness -0.12 on the video's
    /// luma, about -0.14 of full scale in RGB), as a save's <c>eq</c> makes it.
    /// </summary>
    private static readonly float[] _fitShade = FitShade(0.9f, -0.14f);

    private static readonly SKColor _captionBox = new(0, 0, 0, CAPTION_BOX_ALPHA);

    /// <summary>A plain card's background: lighter in the middle, darker at the edges, as ffmpeg's vignette draws it.</summary>
    private static readonly SKColor _cardCentre = new(0x24, 0x29, 0x35);
    private static readonly SKColor _cardEdge = new(0x0E, 0x10, 0x15);
    private static readonly SKColor _cardSubtitle = new(0xB9, 0xC3, 0xD6);
    private static readonly SKColor _cardAccent = new(0x4D, 0x9D, 0xFF);
    private static readonly SKColor _headlinePanel = new(0x10, 0x12, 0x17, HEADLINE_PANEL_ALPHA);
    /// <summary>Each lettering's typeface, found once.</summary>
    private static readonly ConcurrentDictionary<CaptionFont, SKTypeface> _captionTypefaces = new();

    /// <summary>The families tried for each lettering, the first this computer has winning; none found, the plain one.</summary>
    private static readonly Dictionary<CaptionFont, string[]> _fontFamilies = new()
    {
        [CaptionFont.Poster] = ["Impact", "Anton", "Bebas Neue", "Oswald", "Arial Black", "DejaVu Sans Condensed"],
        [CaptionFont.Classic] = ["Georgia", "Cambria", "Times New Roman", "DejaVu Serif", "Liberation Serif", "Noto Serif", "serif"],
        [CaptionFont.Typewriter] = ["Consolas", "Cascadia Mono", "Courier New", "DejaVu Sans Mono", "Liberation Mono", "Noto Sans Mono", "monospace"],
        [CaptionFont.Friendly] = ["Nunito", "Quicksand", "Varela Round", "Trebuchet MS", "Ubuntu", "Verdana"],
    };

    /// <summary>How the plain face is drawn for a lettering none of whose families this computer has, so it still differs from Clean.</summary>
    private static readonly Dictionary<CaptionFont, (SKFontStyleWeight Weight, SKFontStyleWidth Width)> _fallbackStyles = new()
    {
        [CaptionFont.Poster] = (SKFontStyleWeight.Black, SKFontStyleWidth.Condensed),
        [CaptionFont.Classic] = (SKFontStyleWeight.ExtraLight, SKFontStyleWidth.Normal),
        [CaptionFont.Typewriter] = (SKFontStyleWeight.Light, SKFontStyleWidth.Normal),
        [CaptionFont.Friendly] = (SKFontStyleWeight.Normal, SKFontStyleWidth.Normal),
    };

    /// <summary>True when <paramref name="moment"/> changes the picture at all; if not, it can be shown as it is.</summary>
    public static bool Changes(PictureMoment moment) =>
        Shapes(moment)
        || moment.Level < 1
        || (moment.ApplyCrop && moment.Looks.Crop != null)
        || moment.ZoomWindow is { IsWhole: false }
        || moment.Looks.HiddenAt(moment.ResultMs).Any()
        || moment.Looks.MarksAt(moment.ResultMs).Any()
        || moment.Looks.CaptionsAt(moment.ResultMs).Any();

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
            if (Shapes(moment))
            {
                return Shaped(image, moment, PictureRect.Whole);
            }

            PaintOver(image.Bgra, image.Width, image.Height, image.Stride, moment, FrameOf(image.Width, image.Height, moment), RegionOf(moment));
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
        if (Shapes(moment))
        {
            return Shaped(cropped, moment, crop);
        }

        PaintOver(cropped.Bgra, width, height, stride, moment, new SKRectI(0, 0, width, height), crop);
        return cropped;
    }

    /// <summary>
    /// The size a picture <paramref name="frameWidth"/> by <paramref name="frameHeight"/> is drawn at in
    /// <paramref name="shape"/>: as tall as the picture, and the shape's width for that height.
    /// </summary>
    public static (int Width, int Height) ShapedSize(PictureShape shape, int frameWidth, int frameHeight)
    {
        if (shape.CanvasWidth <= 0 || shape.CanvasHeight <= 0)
        {
            return (frameWidth, frameHeight);
        }

        var height = Math.Max(MIN_SHAPED_SIDE, frameHeight);
        return (Math.Max(MIN_SHAPED_SIDE, (int)Math.Round(height * (double)shape.CanvasWidth / shape.CanvasHeight)), height);
    }

    /// <summary>True when the moment makes the picture into another shape.</summary>
    private static bool Shapes(PictureMoment moment) => moment.ApplyCrop && moment.Shape is { CanvasWidth: > 0, CanvasHeight: > 0 };

    /// <summary>
    /// <paramref name="framed"/> (the picture as cropped, showing <paramref name="region"/> of the source) made into the
    /// moment's shape: the marks and close-up drawn on the picture, then the shape made, then the words laid out on the
    /// shape itself, as a save does. <paramref name="framed"/> is disposed; dispose what is returned.
    /// </summary>
    private static DecodedImage Shaped(DecodedImage framed, PictureMoment moment, PictureRect region)
    {
        var shape = moment.Shape!.Value;
        PaintPicture(framed.Bgra, framed.Width, framed.Height, framed.Stride, moment, new SKRectI(0, 0, framed.Width, framed.Height), region);
        var (width, height) = ShapedSize(shape, framed.Width, framed.Height);
        var stride = width * BGRA_BYTES_PER_PIXEL;
        var buffer = DecodedImage.RentBuffer(stride * height);
        DecodedImage shaped;
        try
        {
            PaintShape(framed.Bgra, framed.Width, framed.Height, framed.Stride, shape, buffer, width, height, stride);
            shaped = new DecodedImage(width, height, stride, buffer, stride * height);
        }
        catch
        {
            DecodedImage.ReturnBuffer(buffer);
            throw;
        }

        PaintWords(shaped.Bgra, width, height, stride, moment, new SKRectI(0, 0, width, height));
        if (AroundWindow(shape, framed.Width, framed.Height) is { } window)
        {
            using (shaped)
            {
                PaintAround(framed.Bgra, framed.Width, framed.Height, framed.Stride, shaped.Bgra, width, height, stride, window);
            }

            return framed;
        }

        framed.Dispose();
        return shaped;
    }

    /// <summary>
    /// Where the frame lies on a <paramref name="width"/> by <paramref name="height"/> picture when it is shown with the
    /// rest of the picture round it, in pixels; null when it is not.
    /// </summary>
    private static SKRect? AroundWindow(PictureShape shape, int width, int height) =>
        shape.Around && shape.WindowX is { } x && Reframe.WindowShare((shape.CanvasWidth, shape.CanvasHeight), (width, height)) is { } share
            ? SKRect.Create((float)(Reframe.LeftOf(x, share) * width), 0, (float)(share * width), height)
            : null;

    /// <summary>The picture darkened, with the frame (as saved, words and all) laid back over it at <paramref name="window"/>.</summary>
    private static unsafe void PaintAround(
        byte[] picture, int width, int height, int stride, byte[] frame, int frameWidth, int frameHeight, int frameStride, SKRect window)
    {
        fixed (byte* pixels = picture)
        fixed (byte* framePixels = frame)
        {
            using var bitmap = Install(pixels, width, height, stride);
            using SKCanvas canvas = new(bitmap);
            using SKPaint veil = new() { Color = new SKColor(0, 0, 0, AROUND_SHADE_ALPHA) };
            canvas.DrawRect(SKRect.Create(0, 0, width, height), veil);
            using var shaped = SKImage.FromPixels(new SKImageInfo(frameWidth, frameHeight, SKColorType.Bgra8888, SKAlphaType.Premul), (nint)framePixels, frameStride);
            canvas.DrawImage(shaped, SKRect.Create(0, 0, frameWidth, frameHeight), window, _zoomSampling);
        }
    }

    /// <summary>
    /// Draws <paramref name="moment"/> onto a tightly packed BGRA frame (a streamed preview picture). Without a crop the
    /// frame itself is drawn on and returned; with one, the cropped picture is written to <paramref name="cropBuffer"/>
    /// (grown when too small) and that is returned with its size.
    /// </summary>
    /// <remarks>
    /// Made into a shape (<see cref="PictureMoment.Shape"/>), the shaped picture is written to
    /// <paramref name="shapeBuffer"/> (grown when too small) and that is returned with its size.
    /// </remarks>
    public static (byte[] Pixels, int Width, int Height) Apply(
        byte[] pixels, int width, int height, PictureMoment moment, ref byte[]? cropBuffer, ref byte[]? shapeBuffer)
    {
        if (!Changes(moment))
        {
            return (pixels, width, height);
        }

        var stride = width * BGRA_BYTES_PER_PIXEL;
        PaintHidden(pixels, width, height, stride, moment);
        var (framed, framedWidth, framedHeight, region) = (pixels, width, height, PictureRect.Whole);
        if (!moment.ApplyCrop || moment.Looks.Crop is not { } crop)
        {
            if (!Shapes(moment))
            {
                PaintOver(pixels, width, height, stride, moment, FrameOf(width, height, moment), RegionOf(moment));
                return (pixels, width, height);
            }
        }
        else
        {
            var (x, y, croppedWidth, croppedHeight) = crop.ToPixels(width, height, even: false);
            var croppedStride = croppedWidth * BGRA_BYTES_PER_PIXEL;
            if (cropBuffer == null || cropBuffer.Length < croppedStride * croppedHeight)
            {
                cropBuffer = new byte[croppedStride * croppedHeight];
            }

            CopyRegion(pixels, stride, x, y, croppedWidth, croppedHeight, cropBuffer, croppedStride);
            if (!Shapes(moment))
            {
                PaintOver(cropBuffer, croppedWidth, croppedHeight, croppedStride, moment, new SKRectI(0, 0, croppedWidth, croppedHeight), crop);
                return (cropBuffer, croppedWidth, croppedHeight);
            }

            (framed, framedWidth, framedHeight, region) = (cropBuffer, croppedWidth, croppedHeight, crop);
        }

        var framedStride = framedWidth * BGRA_BYTES_PER_PIXEL;
        PaintPicture(framed, framedWidth, framedHeight, framedStride, moment, new SKRectI(0, 0, framedWidth, framedHeight), region);
        var shape = moment.Shape!.Value;
        var (shapedWidth, shapedHeight) = ShapedSize(shape, framedWidth, framedHeight);
        var shapedStride = shapedWidth * BGRA_BYTES_PER_PIXEL;
        if (shapeBuffer == null || shapeBuffer.Length < shapedStride * shapedHeight)
        {
            shapeBuffer = new byte[shapedStride * shapedHeight];
        }

        PaintShape(framed, framedWidth, framedHeight, framedStride, shape, shapeBuffer, shapedWidth, shapedHeight, shapedStride);
        PaintWords(shapeBuffer, shapedWidth, shapedHeight, shapedStride, moment, new SKRectI(0, 0, shapedWidth, shapedHeight));
        if (AroundWindow(shape, framedWidth, framedHeight) is { } window)
        {
            PaintAround(framed, framedWidth, framedHeight, framedStride, shapeBuffer, shapedWidth, shapedHeight, shapedStride, window);
            return (framed, framedWidth, framedHeight);
        }

        return (shapeBuffer, shapedWidth, shapedHeight);
    }

    /// <summary>
    /// A transparent <paramref name="width"/> by <paramref name="height"/> PNG with <paramref name="caption"/> drawn on it,
    /// for ffmpeg to lay over a video: the same words, box and place as the preview shows.
    /// </summary>
    public static byte[] RenderCaptionPng(Caption caption, int width, int height) => RenderCaptionsPng([caption], width, height);

    /// <summary>
    /// <paramref name="captions"/> drawn in order on one transparent picture, as they look laid over each other: where
    /// they show together in a save. None makes a clear picture.
    /// </summary>
    public static byte[] RenderCaptionsPng(IReadOnlyList<Caption> captions, int width, int height) =>
        RenderPng(width, height, (canvas, frame) =>
        {
            foreach (var caption in captions)
            {
                DrawCaption(canvas, frame, caption);
            }
        });

    /// <summary>Blurs or covers the hidden areas showing at the moment, in place.</summary>
    private static unsafe void PaintHidden(byte[] bgra, int width, int height, int stride, PictureMoment moment)
    {
        var areas = moment.Looks.HiddenAt(moment.ResultMs).ToList();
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

    /// <summary>
    /// A small picture of a caption style for its chip in the Text tab: <paramref name="caption"/> over a plain
    /// picture-like background, <paramref name="width"/> by <paramref name="height"/>, as PNG.
    /// </summary>
    public static byte[] RenderStyleSamplePng(Caption caption, int width, int height)
    {
        SKImageInfo info = new(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        var canvas = surface.Canvas;
        using (SKPaint background = new()
        {
            Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(width, height), [_sampleTop, _sampleBottom], SKShaderTileMode.Clamp)
        })
        {
            canvas.DrawRect(0, 0, width, height, background);
        }

        DrawCaption(canvas, new SKRectI(0, 0, width, height), caption);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>
    /// A transparent <paramref name="width"/> by <paramref name="height"/> PNG with <paramref name="mark"/> drawn on it,
    /// the frame showing <paramref name="region"/> of the source picture (the crop, or all of it), for ffmpeg to lay over
    /// a video.
    /// </summary>
    public static byte[] RenderMarkPng(PictureMark mark, int width, int height, PictureRect region) => RenderMarksPng([mark], width, height, region);

    /// <summary><paramref name="marks"/> drawn in order on one transparent picture, as <see cref="RenderMarkPng"/> draws each.</summary>
    public static byte[] RenderMarksPng(IReadOnlyList<PictureMark> marks, int width, int height, PictureRect region) =>
        RenderPng(width, height, (canvas, frame) =>
        {
            foreach (var mark in marks)
            {
                DrawMark(canvas, frame, region, mark);
            }
        });

    /// <summary>
    /// Boxes in pixels on a <paramref name="width"/> by <paramref name="height"/> PNG: black on clear, to cover what is
    /// under them, or (<paramref name="mask"/>) white on black, to say where a blurred copy shows through.
    /// </summary>
    public static byte[] RenderBoxesPng(IReadOnlyList<(int X, int Y, int Width, int Height)> boxes, int width, int height, bool mask) =>
        RenderPng(width, height, (canvas, _) =>
        {
            if (mask)
            {
                canvas.Clear(SKColors.Black);
            }

            using SKPaint paint = new() { Color = mask ? SKColors.White : SKColors.Black, IsAntialias = false, Style = SKPaintStyle.Fill };
            foreach (var (x, y, w, h) in boxes)
            {
                canvas.DrawRect(SKRect.Create(x, y, w, h), paint);
            }
        });

    /// <summary>A transparent <paramref name="width"/> by <paramref name="height"/> PNG with <paramref name="draw"/> drawn on it.</summary>
    private static byte[] RenderPng(int width, int height, Action<SKCanvas, SKRectI> draw)
    {
        SKImageInfo info = new(Math.Max(1, width), Math.Max(1, height), SKColorType.Bgra8888, SKAlphaType.Premul);
        using SKBitmap bitmap = new(info);
        using (SKCanvas canvas = new(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            draw(canvas, new SKRectI(0, 0, info.Width, info.Height));
        }

        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>A mark's colour as drawn.</summary>
    public static SKColor ColorOf(MarkColor color) => color switch
    {
        MarkColor.Yellow => new SKColor(0xFF, 0xD0, 0x1A),
        MarkColor.Green => new SKColor(0x2E, 0xCC, 0x5A),
        MarkColor.Blue => new SKColor(0x2F, 0x8C, 0xFF),
        MarkColor.White => SKColors.White,
        _ => new SKColor(0xF0, 0x3A, 0x3A)
    };

    /// <summary>How thick a mark's lines are on a picture <paramref name="frameHeight"/> pixels tall.</summary>
    public static float LineWidthOf(MarkThickness thickness, int frameHeight) =>
        Math.Max(MIN_MARK_PIXELS, frameHeight * thickness switch
        {
            MarkThickness.Thin => THIN_MARK,
            MarkThickness.Thick => THICK_MARK,
            _ => MEDIUM_MARK
        });

    /// <summary>
    /// Draws the marks showing at the moment, then the close-up, then the captions and the fade, inside
    /// <paramref name="frame"/>, which shows <paramref name="region"/> of the source picture.
    /// </summary>
    private static void PaintOver(byte[] bgra, int width, int height, int stride, PictureMoment moment, SKRectI frame, PictureRect region)
    {
        PaintPicture(bgra, width, height, stride, moment, frame, region);
        PaintWords(bgra, width, height, stride, moment, frame);
    }

    /// <summary>
    /// Draws what belongs to the picture itself at the moment, inside <paramref name="frame"/> (which shows
    /// <paramref name="region"/> of the source picture): the marks, then the close-up.
    /// </summary>
    private static unsafe void PaintPicture(byte[] bgra, int width, int height, int stride, PictureMoment moment, SKRectI frame, PictureRect region)
    {
        var marks = moment.Looks.MarksAt(moment.ResultMs).ToList();
        var zoom = moment.ZoomWindow is { IsWhole: false } window ? window : (PictureRect?)null;
        if (marks.Count == 0 && zoom == null)
        {
            return;
        }

        fixed (byte* pixels = bgra)
        {
            using var bitmap = Install(pixels, width, height, stride);
            using SKCanvas canvas = new(bitmap);
            foreach (var mark in marks)
            {
                var centre = new SKPoint(
                    frame.Left + (float)((mark.Area.X + (mark.Area.Width / 2) - region.X) / region.Width * frame.Width),
                    frame.Top + (float)((mark.Area.Y + (mark.Area.Height / 2) - region.Y) / region.Height * frame.Height));
                using (Posed(canvas, moment, mark.Id, centre, frame))
                {
                    DrawMark(canvas, frame, region, mark);
                }
            }

            if (zoom is { } closeUp)
            {
                ZoomInto(canvas, bitmap, frame, closeUp);
            }
        }
    }

    /// <summary>
    /// Draws what is laid over the finished picture at the moment, inside <paramref name="frame"/>: the cards'
    /// backgrounds, the captions, then the fade.
    /// </summary>
    private static unsafe void PaintWords(byte[] bgra, int width, int height, int stride, PictureMoment moment, SKRectI frame)
    {
        var captions = moment.Looks.CaptionsAt(moment.ResultMs).ToList();
        if (captions.Count == 0 && moment.Level >= 1)
        {
            return;
        }

        fixed (byte* pixels = bgra)
        {
            using var bitmap = Install(pixels, width, height, stride);
            using SKCanvas canvas = new(bitmap);

            // Cards' backgrounds first, under every caption's words.
            foreach (var card in captions.Where(item => item.IsCard))
            {
                DrawCardBackground(canvas, bitmap, frame, card.Card, moment.CardLevels?.Invoke(card.Id) ?? 1);
            }

            foreach (var caption in captions)
            {
                var (x, y) = MotionCentre(caption, frame.Width, frame.Height);
                using (Posed(canvas, moment, caption.Id, new SKPoint(frame.Left + (float)(x * frame.Width), frame.Top + (float)(y * frame.Height)), frame))
                {
                    DrawCaption(canvas, frame, caption);
                }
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
    /// Makes the <paramref name="width"/> by <paramref name="height"/> picture into <paramref name="shape"/>, written to
    /// <paramref name="target"/>: the window across it scaled to fill the shape (kept to a fraction of a pixel, as a
    /// save's <c>perspective</c> keeps it), or the whole picture fitted inside over a copy of itself scaled to cover the
    /// shape, blurred and darkened, as a save's <see cref="ClipReel.FitOverBlur"/> makes it.
    /// </summary>
    private static unsafe void PaintShape(
        byte[] source, int width, int height, int stride, PictureShape shape, byte[] target, int targetWidth, int targetHeight, int targetStride)
    {
        fixed (byte* from = source)
        fixed (byte* to = target)
        {
            using var picture = SKImage.FromPixels(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul), (nint)from, stride);
            using var bitmap = Install(to, targetWidth, targetHeight, targetStride);
            using SKCanvas canvas = new(bitmap);
            var whole = SKRect.Create(0, 0, targetWidth, targetHeight);
            if (shape.WindowX is { } x && Reframe.WindowShare((shape.CanvasWidth, shape.CanvasHeight), (width, height)) is { } share)
            {
                var window = SKRect.Create((float)(Reframe.LeftOf(x, share) * width), 0, (float)(share * width), height);
                canvas.DrawImage(picture, window, whole, _zoomSampling);
                return;
            }

            // The copy behind: scaled to cover the shape, its middle kept, blurred, then darkened and a little greyer.
            var cover = Math.Max((float)targetWidth / width, (float)targetHeight / height);
            var (coverWidth, coverHeight) = (targetWidth / cover, targetHeight / cover);
            var middle = SKRect.Create((width - coverWidth) / 2, (height - coverHeight) / 2, coverWidth, coverHeight);
            canvas.DrawImage(picture, middle, whole, _zoomSampling);
            using (var behind = SKImage.FromPixelCopy(bitmap.Info, bitmap.GetPixels(), bitmap.RowBytes))
            {
                var sigma = Math.Max(1f, Math.Min(targetWidth, targetHeight) / FIT_BLUR_DIVISOR * FIT_BLUR_SIGMA_PER_RADIUS);
                using var blur = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp);
                using var shade = SKColorFilter.CreateColorMatrix(_fitShade);
                using SKPaint paint = new() { ImageFilter = blur, ColorFilter = shade };
                canvas.Clear(SKColors.Black);
                canvas.DrawImage(behind, 0, 0, paint);
            }

            var fit = Math.Min((float)targetWidth / width, (float)targetHeight / height);
            var (fitWidth, fitHeight) = ((float)Math.Round(width * fit), (float)Math.Round(height * fit));
            var place = SKRect.Create((float)Math.Floor((targetWidth - fitWidth) / 2), (float)Math.Floor((targetHeight - fitHeight) / 2), fitWidth, fitHeight);
            canvas.DrawImage(picture, SKRect.Create(0, 0, width, height), place, _fitSampling);
        }
    }

    /// <summary>
    /// Sets the canvas up to draw one caption or mark as its animation shows it now: see-through, lower down or smaller
    /// about <paramref name="centre"/>. Disposing puts the canvas back.
    /// </summary>
    private static SKAutoCanvasRestore Posed(SKCanvas canvas, PictureMoment moment, Guid id, SKPoint centre, SKRectI frame)
    {
        var pose = moment.Poses?.Invoke(id) ?? LookPose.Still;
        SKAutoCanvasRestore restore = new(canvas, true);
        if (pose.IsStill)
        {
            return restore;
        }

        if (pose.Alpha < 1)
        {
            using SKPaint layer = new() { Color = new SKColor(0, 0, 0, (byte)Math.Round(Math.Clamp(pose.Alpha, 0, 1) * byte.MaxValue)) };
            canvas.SaveLayer(layer);
        }

        canvas.Translate(0, (float)(pose.Rise * frame.Height));
        if (pose.Scale < 1)
        {
            canvas.Scale((float)pose.Scale, (float)pose.Scale, centre.X, centre.Y);
        }

        return restore;
    }

    /// <summary>
    /// A card's background over <paramref name="frame"/>: plain and dark, or the picture blurred and darkened;
    /// <paramref name="level"/> of it, so it can come and go.
    /// </summary>
    private static void DrawCardBackground(SKCanvas canvas, SKBitmap bitmap, SKRectI frame, CaptionCard card, double level)
    {
        if (level <= 0 || frame.Width <= 0 || frame.Height <= 0)
        {
            return;
        }

        using SKAutoCanvasRestore restore = new(canvas, true);
        if (level < 1)
        {
            using SKPaint layer = new() { Color = new SKColor(0, 0, 0, (byte)Math.Round(level * byte.MaxValue)) };
            canvas.SaveLayer(layer);
        }

        var area = SKRect.Create(frame.Left, frame.Top, frame.Width, frame.Height);
        canvas.ClipRect(area);
        if (card == CaptionCard.Blurred)
        {
            using SKBitmap region = new();
            if (bitmap.ExtractSubset(region, frame))
            {
                using var copy = SKImage.FromPixelCopy(region.Info, region.GetPixels(), region.RowBytes);
                var sigma = Math.Max(MIN_BLUR_SIGMA, frame.Height * CARD_BLUR_PER_HEIGHT);
                using var blur = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp);
                using SKPaint blurred = new() { ImageFilter = blur };
                canvas.DrawImage(copy, frame.Left, frame.Top, blurred);
            }

            using SKPaint shade = new() { Color = new SKColor(0, 0, 0, CARD_BLUR_SHADE_ALPHA) };
            canvas.DrawRect(area, shade);
            return;
        }

        var radius = (float)Math.Sqrt(((double)frame.Width * frame.Width) + ((double)frame.Height * frame.Height)) / 2;
        using var shader = SKShader.CreateRadialGradient(new SKPoint(area.MidX, area.MidY), radius, [_cardCentre, _cardEdge], SKShaderTileMode.Clamp);
        using SKPaint fill = new() { Shader = shader, IsAntialias = true };
        canvas.DrawRect(area, fill);
    }

    /// <summary>Fills <paramref name="frame"/> with the <paramref name="window"/> of it, scaled up smoothly.</summary>
    /// <remarks>
    /// The window is kept to a fraction of a pixel, as a save's <c>perspective</c> keeps it: rounded to whole pixels, a
    /// slow glide would step from pixel to pixel and shake.
    /// </remarks>
    private static void ZoomInto(SKCanvas canvas, SKBitmap bitmap, SKRectI frame, PictureRect window)
    {
        using SKBitmap region = new();
        if (frame.Width <= 0 || frame.Height <= 0 || !bitmap.ExtractSubset(region, frame))
        {
            return;
        }

        var source = SKRect.Create(
            (float)(window.X * frame.Width), (float)(window.Y * frame.Height), (float)(window.Width * frame.Width), (float)(window.Height * frame.Height));
        source.Intersect(SKRect.Create(0, 0, frame.Width, frame.Height));
        if (source.Width <= 0 || source.Height <= 0)
        {
            return;
        }

        using var copy = SKImage.FromPixelCopy(region.Info, region.GetPixels(), region.RowBytes);
        canvas.DrawImage(copy, source, SKRect.Create(frame.Left, frame.Top, frame.Width, frame.Height), _zoomSampling);
    }

    /// <summary>One mark: an arrow or a box outline in its colour, with a soft shadow so it shows on light and dark alike.</summary>
    private static void DrawMark(SKCanvas canvas, SKRectI frame, PictureRect region, PictureMark mark)
    {
        var left = frame.Left + (float)((mark.Area.X - region.X) / region.Width * frame.Width);
        var top = frame.Top + (float)((mark.Area.Y - region.Y) / region.Height * frame.Height);
        var right = frame.Left + (float)((mark.Area.Right - region.X) / region.Width * frame.Width);
        var bottom = frame.Top + (float)((mark.Area.Bottom - region.Y) / region.Height * frame.Height);
        var thickness = LineWidthOf(mark.Thickness, frame.Height);
        using SKPaint shadow = new()
        {
            Color = new SKColor(0, 0, 0, MARK_SHADOW_ALPHA),
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = thickness + 2,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round
        };
        using SKPaint pen = new()
        {
            Color = ColorOf(mark.Color),
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = thickness,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round
        };

        canvas.Save();
        canvas.ClipRect(SKRect.Create(frame.Left, frame.Top, frame.Width, frame.Height));
        if (mark.Shape == MarkShape.Box)
        {
            var box = SKRect.Create(left, top, right - left, bottom - top);
            box.Inflate(-thickness / 2, -thickness / 2);
            canvas.DrawRect(box, shadow);
            canvas.DrawRect(box, pen);
        }
        else
        {
            using var arrow = ArrowPath(mark.Tip, left, top, right, bottom, thickness);
            canvas.DrawPath(arrow, shadow);
            canvas.DrawPath(arrow, pen);
        }

        canvas.Restore();
    }

    /// <summary>An arrow's line from its tail corner to its tip corner, with a head of two strokes at the tip.</summary>
    private static SKPath ArrowPath(ArrowTip tip, float left, float top, float right, float bottom, float thickness)
    {
        var to = tip switch
        {
            ArrowTip.TopLeft => new SKPoint(left, top),
            ArrowTip.TopRight => new SKPoint(right, top),
            ArrowTip.BottomLeft => new SKPoint(left, bottom),
            _ => new SKPoint(right, bottom)
        };
        var from = new SKPoint(left + right - to.X, top + bottom - to.Y);
        var angle = Math.Atan2(to.Y - from.Y, to.X - from.X);
        var length = Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2));
        var head = (float)Math.Min(length * 0.45, Math.Max(MIN_ARROW_HEAD, thickness * ARROW_HEAD_PER_THICKNESS));

        // The tip pulled in by half a line, so the rounded end lands on the point rather than past it.
        var tipX = to.X - (float)(Math.Cos(angle) * thickness / 2);
        var tipY = to.Y - (float)(Math.Sin(angle) * thickness / 2);
        SKPath path = new();
        path.MoveTo(from);
        path.LineTo(tipX, tipY);
        path.MoveTo(tipX - (float)(Math.Cos(angle - ARROW_HEAD_ANGLE) * head), tipY - (float)(Math.Sin(angle - ARROW_HEAD_ANGLE) * head));
        path.LineTo(tipX, tipY);
        path.LineTo(tipX - (float)(Math.Cos(angle + ARROW_HEAD_ANGLE) * head), tipY - (float)(Math.Sin(angle + ARROW_HEAD_ANGLE) * head));
        return path;
    }

    /// <summary>
    /// Where <paramref name="caption"/>'s box falls on a <paramref name="frameWidth"/> by <paramref name="frameHeight"/>
    /// picture, as fractions of it, so the editor can find it under the pointer; null when it has no words.
    /// </summary>
    public static PictureRect? CaptionArea(Caption caption, int frameWidth, int frameHeight)
    {
        if (caption.IsStyled)
        {
            if (frameWidth <= 0 || frameHeight <= 0)
            {
                return null;
            }

            using var styled = StyledLayoutOf(caption, new SKRectI(0, 0, frameWidth, frameHeight));
            return styled is { } laid
                ? new PictureRect(laid.Block.Left / frameWidth, laid.Block.Top / frameHeight, laid.Block.Width / frameWidth, laid.Block.Height / frameHeight)
                : null;
        }

        if (caption.HasSubtitle)
        {
            var whole = new SKRectI(0, 0, Math.Max(0, frameWidth), Math.Max(0, frameHeight));
            if (frameWidth <= 0 || frameHeight <= 0 || (caption.IsCard ? CardLayoutOf(caption, whole) : HeadlineLayoutOf(caption, whole)) is not { } card)
            {
                return null;
            }

            using (card.Title)
            using (card.Subtitle)
            {
                var block = card.Block;
                return new PictureRect(block.Left / frameWidth, block.Top / frameHeight, block.Width / frameWidth, block.Height / frameHeight);
            }
        }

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

    /// <summary>
    /// What an animated caption grows from and shrinks to, as fractions of the frame: the middle of its words (a
    /// headline sits to the left), or of the frame for a card.
    /// </summary>
    public static (double X, double Y) MotionCentre(Caption caption, int frameWidth, int frameHeight)
    {
        if ((caption.IsHeadline || caption.IsStyled) && CaptionArea(caption, frameWidth, frameHeight) is { } area)
        {
            return (area.X + (area.Width / 2), area.Y + (area.Height / 2));
        }

        return LookMotion.CentreOf(caption.IsCard ? CaptionPlacement.Middle : caption.Placement);
    }

    /// <summary>One caption: white words on a dark rounded box, centred across the frame at its place.</summary>
    private static void DrawCaption(SKCanvas canvas, SKRectI frame, Caption caption)
    {
        if (caption.IsCard)
        {
            DrawCardWords(canvas, frame, caption);
            return;
        }

        if (caption.IsHeadline)
        {
            DrawHeadline(canvas, frame, caption);
            return;
        }

        if (caption.IsStyled)
        {
            using var styled = StyledLayoutOf(caption, frame);
            if (styled != null)
            {
                DrawStyled(canvas, styled);
            }

            return;
        }

        if (Layout(caption, frame) is not { } layout)
        {
            return;
        }

        using var font = layout.Font;
        var corner = font.Size * CAPTION_CORNER;
        using SKPaint box = new() { Color = _captionBox, IsAntialias = true, ImageFilter = caption.CastsShadow ? PanelShadow(font.Size) : null };
        canvas.DrawRoundRect(layout.Box, corner, corner, box);
        using SKPaint words = new() { Color = ColorOf(caption.Color), IsAntialias = true };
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

        var wanted = Math.Max(MIN_CAPTION_PIXELS, Unit(frame) * SizeOf(caption.Size));
        SKFont font = new(TypefaceOf(caption.Font), wanted) { Subpixel = true, Edging = SKFontEdging.Antialias };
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
            CaptionPlacement.Top => frame.Top + TopRoom(frame, margin),
            CaptionPlacement.Middle => frame.Top + ((frame.Height - boxHeight) / 2),
            _ => frame.Bottom - BottomRoom(frame, margin) - boxHeight
        };

        return new CaptionLayout(text, font, SKRect.Create(left, top, boxWidth, boxHeight), new SKPoint(left + padX, top + padY - metrics.Ascent));
    }

    /// <summary>A card's words: a short accent bar, the big title and the smaller second line, centred on the frame.</summary>
    private static void DrawCardWords(SKCanvas canvas, SKRectI frame, Caption caption)
    {
        if (CardLayoutOf(caption, frame) is not { } layout)
        {
            return;
        }

        using var title = layout.Title;
        using var subtitle = layout.Subtitle;
        using SKPaint accent = new() { Color = AccentOf(caption.Color), IsAntialias = true };
        var corner = layout.Bar.Height / 2;
        canvas.DrawRoundRect(layout.Bar, corner, corner, accent);
        using SKPaint words = new() { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText(layout.TitleText, layout.TitleOrigin.X, layout.TitleOrigin.Y, SKTextAlign.Left, title, words);
        if (layout.SubtitleText.Length > 0)
        {
            using SKPaint second = new() { Color = _cardSubtitle, IsAntialias = true };
            canvas.DrawText(layout.SubtitleText, layout.SubtitleOrigin.X, layout.SubtitleOrigin.Y, SKTextAlign.Left, subtitle, second);
        }
    }

    /// <summary>Where a card's bar, title and second line go on <paramref name="frame"/>; the caller disposes the fonts. Null with no words.</summary>
    private static CardLayout? CardLayoutOf(Caption caption, SKRectI frame)
    {
        var text = PictureLooks.CleanCaption(caption.Text);
        if (text.Length == 0 || frame.Width <= 0 || frame.Height <= 0)
        {
            return null;
        }

        var room = frame.Width * CARD_MAX_WIDTH;
        var (titleText, title) = Fitted(text, Math.Max(MIN_CAPTION_PIXELS, Unit(frame) * CARD_TITLE), room, caption.Font);
        var (subtitleText, subtitle) = Fitted(PictureLooks.CleanCaption(caption.Subtitle), Math.Max(MIN_CAPTION_PIXELS, Unit(frame) * CARD_SUBTITLE), room, caption.Font);
        var gap = Unit(frame) * CARD_GAP;
        var barHeight = Math.Max(MIN_MARK_PIXELS, Unit(frame) * CARD_BAR_HEIGHT);
        var titleHeight = title.Metrics.Descent - title.Metrics.Ascent;
        var subtitleHeight = subtitleText.Length > 0 ? gap + subtitle.Metrics.Descent - subtitle.Metrics.Ascent : 0;
        var blockHeight = barHeight + gap + titleHeight + subtitleHeight;
        var top = frame.Top + ((frame.Height - blockHeight) / 2);
        var middle = frame.Left + (frame.Width / 2f);
        var titleWidth = title.MeasureText(titleText);
        var subtitleWidth = subtitleText.Length > 0 ? subtitle.MeasureText(subtitleText) : 0;
        var barWidth = frame.Width * CARD_BAR_WIDTH;
        var blockWidth = Math.Max(barWidth, Math.Max(titleWidth, subtitleWidth));
        var titleTop = top + barHeight + gap;
        return new CardLayout(
            titleText,
            title,
            new SKPoint(middle - (titleWidth / 2), titleTop - title.Metrics.Ascent),
            subtitleText,
            subtitle,
            new SKPoint(middle - (subtitleWidth / 2), titleTop + titleHeight + gap - subtitle.Metrics.Ascent),
            SKRect.Create(middle - (barWidth / 2), top, barWidth, barHeight),
            SKRect.Create(middle - (blockWidth / 2), top, blockWidth, blockHeight));
    }

    /// <summary>A headline: a dark panel with a coloured bar down its left side, the big words, and the second line under them.</summary>
    private static void DrawHeadline(SKCanvas canvas, SKRectI frame, Caption caption)
    {
        if (HeadlineLayoutOf(caption, frame) is not { } layout)
        {
            return;
        }

        using var title = layout.Title;
        using var subtitle = layout.Subtitle;
        var corner = title.Size * HEADLINE_CORNER;
        using SKPaint panel = new() { Color = _headlinePanel, IsAntialias = true, ImageFilter = caption.CastsShadow ? PanelShadow(title.Size) : null };
        canvas.DrawRoundRect(layout.Block, corner, corner, panel);
        using SKPaint accent = new() { Color = AccentOf(caption.Color), IsAntialias = true };
        canvas.Save();
        canvas.ClipRoundRect(new SKRoundRect(layout.Block, corner, corner), antialias: true);
        canvas.DrawRect(layout.Bar, accent);
        canvas.Restore();
        using SKPaint words = new() { Color = SKColors.White, IsAntialias = true };
        canvas.DrawText(layout.TitleText, layout.TitleOrigin.X, layout.TitleOrigin.Y, SKTextAlign.Left, title, words);
        if (layout.SubtitleText.Length > 0)
        {
            using SKPaint second = new() { Color = _cardSubtitle, IsAntialias = true };
            canvas.DrawText(layout.SubtitleText, layout.SubtitleOrigin.X, layout.SubtitleOrigin.Y, SKTextAlign.Left, subtitle, second);
        }
    }

    /// <summary>
    /// Where a headline's panel, bar and two lines go on <paramref name="frame"/>: to the left, at its place, sized by its
    /// size; the caller disposes the fonts. Null with no words.
    /// </summary>
    private static CardLayout? HeadlineLayoutOf(Caption caption, SKRectI frame)
    {
        var text = PictureLooks.CleanCaption(caption.Text);
        if (text.Length == 0 || frame.Width <= 0 || frame.Height <= 0)
        {
            return null;
        }

        var size = Math.Max(MIN_CAPTION_PIXELS, Unit(frame) * SizeOf(caption.Size) * HEADLINE_SCALE);
        var padX = size * HEADLINE_PAD_X;
        var padY = size * HEADLINE_PAD_Y;
        var bar = Math.Max(MIN_MARK_PIXELS, size * HEADLINE_BAR);
        var room = (frame.Width * HEADLINE_MAX_WIDTH) - bar - (2 * padX);
        var (titleText, title) = Fitted(text, size, room, caption.Font);
        var (subtitleText, subtitle) = Fitted(PictureLooks.CleanCaption(caption.Subtitle), Math.Max(MIN_CAPTION_PIXELS, size * HEADLINE_SUBTITLE), room, caption.Font);
        var titleHeight = title.Metrics.Descent - title.Metrics.Ascent;
        var gap = size * HEADLINE_LINE_GAP;
        var subtitleHeight = subtitleText.Length > 0 ? gap + subtitle.Metrics.Descent - subtitle.Metrics.Ascent : 0;
        var textWidth = Math.Max(title.MeasureText(titleText), subtitleText.Length > 0 ? subtitle.MeasureText(subtitleText) : 0);
        var width = bar + (2 * padX) + textWidth;
        var height = (2 * padY) + titleHeight + subtitleHeight;
        var left = frame.Left + (frame.Width * HEADLINE_LEFT);
        var top = caption.Placement switch
        {
            CaptionPlacement.Top => frame.Top + TopRoom(frame, frame.Height * HEADLINE_TOP),
            CaptionPlacement.Middle => frame.Top + ((frame.Height - height) / 2),
            _ => frame.Bottom - BottomRoom(frame, frame.Height * HEADLINE_BOTTOM) - height
        };
        var textLeft = left + bar + padX;
        var titleTop = top + padY;
        return new CardLayout(
            titleText,
            title,
            new SKPoint(textLeft, titleTop - title.Metrics.Ascent),
            subtitleText,
            subtitle,
            new SKPoint(textLeft, titleTop + titleHeight + gap - subtitle.Metrics.Ascent),
            SKRect.Create(left, top, bar, height),
            SKRect.Create(left, top, width, height));
    }

    /// <summary>
    /// The parts of a styled caption on <paramref name="frame"/>: its panels and its runs of words. The caller disposes
    /// it. Null with no words.
    /// </summary>
    private static StyledLayout? StyledLayoutOf(Caption caption, SKRectI frame)
    {
        var text = PictureLooks.CleanCaption(caption.Text);
        if (text.Length == 0 || frame.Width <= 0 || frame.Height <= 0)
        {
            return null;
        }

        return caption.Card switch
        {
            CaptionCard.LowerThird => LowerThirdOf(caption, text, frame),
            CaptionCard.Statement => LinesOf(caption, text, frame, Unit(frame) * StatementSizeOf(caption.Size), STATEMENT_LINES + Taller(frame), centred: true),
            CaptionCard.Label => LabelOf(caption, text, frame),
            _ => LinesOf(caption, text, frame, Unit(frame) * SizeOf(caption.Size), SUBTITLE_LINES + Taller(frame), centred: false)
        };
    }

    /// <summary>A name on a dark panel with what they do on a coloured strip under it, low on the left.</summary>
    private static StyledLayout LowerThirdOf(Caption caption, string text, SKRectI frame)
    {
        var size = Math.Max(MIN_CAPTION_PIXELS, Unit(frame) * SizeOf(caption.Size));
        var padX = size * LOWER_THIRD_PAD_X;
        var padY = size * LOWER_THIRD_PAD_Y;
        var room = (frame.Width * LOWER_THIRD_MAX_WIDTH) - (2 * padX);
        var (nameText, name) = Fitted(text, size, room, caption.Font);
        var (roleText, role) = Fitted(PictureLooks.CleanCaption(caption.Subtitle), Math.Max(MIN_CAPTION_PIXELS, size * LOWER_THIRD_ROLE), room, caption.Font);
        var nameHeight = name.Metrics.Descent - name.Metrics.Ascent;
        var roleHeight = roleText.Length > 0 ? role.Metrics.Descent - role.Metrics.Ascent : 0;
        var namePanel = SKRect.Create(0, 0, name.MeasureText(nameText) + (2 * padX), nameHeight + (2 * padY));
        var rolePanel = roleText.Length > 0 ? SKRect.Create(0, namePanel.Bottom, role.MeasureText(roleText) + (2 * padX), roleHeight + (2 * padY * LOWER_THIRD_ROLE)) : SKRect.Empty;
        var height = namePanel.Height + rolePanel.Height;
        var left = frame.Left + (frame.Width * LOWER_THIRD_LEFT);
        var top = caption.Placement switch
        {
            CaptionPlacement.Top => frame.Top + TopRoom(frame, frame.Height * HEADLINE_TOP),
            CaptionPlacement.Middle => frame.Top + ((frame.Height - height) / 2),
            _ => frame.Bottom - BottomRoom(frame, frame.Height * LOWER_THIRD_BOTTOM) - height
        };
        namePanel.Offset(left, top);
        var accent = AccentOf(caption.Color);
        List<StyledPanel> panels = [new(namePanel, _headlinePanel, 0)];
        List<StyledRun> runs = [new(nameText, name, new SKPoint(namePanel.Left + padX, namePanel.Top + padY - name.Metrics.Ascent), SKColors.White, false)];
        if (roleText.Length > 0)
        {
            rolePanel.Offset(left, top);
            panels.Add(new StyledPanel(rolePanel, accent, 0));
            runs.Add(new StyledRun(roleText, role, new SKPoint(rolePanel.Left + padX, rolePanel.Top + (padY * LOWER_THIRD_ROLE) - role.Metrics.Ascent), WordsOn(accent), false));
        }
        else
        {
            role.Dispose();
        }

        var block = SKRect.Create(left, top, Math.Max(namePanel.Width, rolePanel.Width), height);
        return new StyledLayout(panels, runs, block, caption.CastsShadow);
    }

    /// <summary>A small tag in capitals on a coloured pill at the picture's left edge.</summary>
    private static StyledLayout LabelOf(Caption caption, string text, SKRectI frame)
    {
        var size = Math.Max(MIN_CAPTION_PIXELS, Unit(frame) * SizeOf(caption.Size) * LABEL_SCALE);
        var padX = size * LABEL_PAD_X;
        var padY = size * LABEL_PAD_Y;
        var (words, font) = Fitted(text.ToUpper(CultureInfo.CurrentCulture), size, (frame.Width * CAPTION_MAX_WIDTH) - (2 * padX), caption.Font);
        var height = font.Metrics.Descent - font.Metrics.Ascent + (2 * padY);
        var width = font.MeasureText(words) + (2 * padX);
        var left = frame.Left + (frame.Width * LOWER_THIRD_LEFT);
        var top = caption.Placement switch
        {
            CaptionPlacement.Top => frame.Top + TopRoom(frame, frame.Height * HEADLINE_TOP),
            CaptionPlacement.Middle => frame.Top + ((frame.Height - height) / 2),
            _ => frame.Bottom - BottomRoom(frame, frame.Height * HEADLINE_BOTTOM) - height
        };
        var pill = SKRect.Create(left, top, width, height);
        var colour = caption.Color == CaptionColor.White ? SKColors.White : ColorOf(caption.Color);
        return new StyledLayout(
            [new StyledPanel(pill, colour, height / 2)],
            [new StyledRun(words, font, new SKPoint(left + padX, top + padY - font.Metrics.Ascent), WordsOn(colour), false)],
            pill,
            caption.CastsShadow);
    }

    /// <summary>
    /// Outlined words without a box, over as many as <paramref name="maxLines"/> lines, smaller until they fit: subtitles
    /// low across the picture, or a statement in the middle with its second line under it.
    /// </summary>
    private static StyledLayout LinesOf(Caption caption, string text, SKRectI frame, float size, int maxLines, bool centred)
    {
        var room = frame.Width * CAPTION_MAX_WIDTH;
        var (lines, font) = Wrapped(text, Math.Max(MIN_CAPTION_PIXELS, size), room, maxLines, caption.Font);
        var lineHeight = (font.Metrics.Descent - font.Metrics.Ascent) * LINE_SPACING;
        var second = centred ? PictureLooks.CleanCaption(caption.Subtitle) : string.Empty;
        var (secondText, secondFont) = Fitted(second, Math.Max(MIN_CAPTION_PIXELS, font.Size * STATEMENT_SECOND), room, caption.Font);
        var secondHeight = secondText.Length > 0 ? (font.Size * CARD_GAP * 4) + secondFont.Metrics.Descent - secondFont.Metrics.Ascent : 0;
        var height = (lineHeight * lines.Count) + secondHeight;
        var margin = frame.Height * (centred ? CAPTION_MARGIN : SUBTITLE_MARGIN);
        var top = caption.Placement switch
        {
            CaptionPlacement.Top => frame.Top + TopRoom(frame, margin),
            CaptionPlacement.Middle => frame.Top + ((frame.Height - height) / 2),
            _ => frame.Bottom - BottomRoom(frame, margin) - height
        };
        var middle = frame.Left + (frame.Width / 2f);
        var colour = ColorOf(caption.Color);
        List<StyledRun> runs = [];
        var widest = 0f;
        for (var index = 0; index < lines.Count; index++)
        {
            var width = font.MeasureText(lines[index]);
            widest = Math.Max(widest, width);
            var run = index == 0 ? font : new SKFont(font.Typeface, font.Size) { Subpixel = true, Edging = SKFontEdging.Antialias };
            runs.Add(new StyledRun(lines[index], run, new SKPoint(middle - (width / 2), top + (index * lineHeight) - font.Metrics.Ascent), colour, true));
        }

        if (secondText.Length > 0)
        {
            var width = secondFont.MeasureText(secondText);
            widest = Math.Max(widest, width);
            runs.Add(new StyledRun(secondText, secondFont, new SKPoint(middle - (width / 2), top + height - secondFont.Metrics.Descent), SKColors.White, true));
        }
        else
        {
            secondFont.Dispose();
        }

        var outline = font.Size * OUTLINE_WIDTH;
        return new StyledLayout([], runs, SKRect.Create(middle - (widest / 2) - outline, top - outline, widest + (2 * outline), height + (2 * outline)), caption.CastsShadow);
    }

    /// <summary>Panels first, then the words: outlined ones get a dark edge and, with <see cref="StyledLayout.Shadow"/>, a soft shadow.</summary>
    private static void DrawStyled(SKCanvas canvas, StyledLayout layout)
    {
        foreach (var panel in layout.Panels)
        {
            using SKPaint fill = new() { Color = panel.Color, IsAntialias = true, ImageFilter = layout.Shadow ? PanelShadow(panel.Rect.Height) : null };
            canvas.DrawRoundRect(panel.Rect, panel.Corner, panel.Corner, fill);
        }

        foreach (var run in layout.Runs)
        {
            if (run.Outlined)
            {
                using SKPaint edge = new()
                {
                    Color = _outline,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = run.Font.Size * OUTLINE_WIDTH,
                    StrokeJoin = SKStrokeJoin.Round,
                    ImageFilter = layout.Shadow ? WordShadow(run.Font.Size) : null
                };
                canvas.DrawText(run.Text, run.Origin.X, run.Origin.Y, SKTextAlign.Left, run.Font, edge);
            }

            using SKPaint words = new() { Color = run.Color, IsAntialias = true };
            canvas.DrawText(run.Text, run.Origin.X, run.Origin.Y, SKTextAlign.Left, run.Font, words);
        }
    }

    /// <summary>Words broken into at most <paramref name="maxLines"/> lines across <paramref name="room"/>, smaller (then cut short) until they fit.</summary>
    private static (IReadOnlyList<string> Lines, SKFont Font) Wrapped(string text, float size, float room, int maxLines, CaptionFont face)
    {
        SKFont font = new(TypefaceOf(face), size) { Subpixel = true, Edging = SKFontEdging.Antialias };
        var words = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        while (true)
        {
            List<string> lines = [];
            var line = string.Empty;
            foreach (var word in words)
            {
                var tried = line.Length == 0 ? word : line + " " + word;
                if (line.Length > 0 && font.MeasureText(tried) > room)
                {
                    lines.Add(line);
                    line = word;
                }
                else
                {
                    line = tried;
                }
            }

            lines.Add(line);
            var fits = lines.Count <= maxLines && lines.All(each => font.MeasureText(each) <= room);
            if (fits || font.Size <= MIN_CAPTION_PIXELS)
            {
                if (!fits)
                {
                    // At the smallest readable size and still too long: the last line that shows gives way to an ellipsis.
                    lines = lines.Take(maxLines).ToList();
                    var last = lines[^1];
                    while (font.MeasureText(last + ELLIPSIS) > room && last.Length > 1)
                    {
                        last = last[..^1].TrimEnd();
                    }

                    lines[^1] = last + ELLIPSIS;
                }

                return (lines, font);
            }

            font.Size = Math.Max(MIN_CAPTION_PIXELS, font.Size * SHRINK_STEP);
        }
    }

    /// <summary>A colour matrix taking saturation to <paramref name="saturation"/> and adding <paramref name="brightness"/> (full scale 1) to each channel.</summary>
    private static float[] FitShade(float saturation, float brightness)
    {
        var rest = 1 - saturation;
        return
        [
            (LUMA_RED * rest) + saturation, LUMA_GREEN * rest, LUMA_BLUE * rest, 0, brightness,
            LUMA_RED * rest, (LUMA_GREEN * rest) + saturation, LUMA_BLUE * rest, 0, brightness,
            LUMA_RED * rest, LUMA_GREEN * rest, (LUMA_BLUE * rest) + saturation, 0, brightness,
            0, 0, 0, 1, 0,
        ];
    }

    /// <summary>One more line of words on a picture taller than it is wide, where lines are short.</summary>
    private static int Taller(SKRectI frame) => frame.Height > frame.Width ? 1 : 0;

    /// <summary>
    /// The short side of <paramref name="frame"/>: words are sized against it, so a tall video's words are not huge. A
    /// phone is held close and its words are read at a glance, so on a tall picture they are a little bigger.
    /// </summary>
    private static float Unit(SKRectI frame) => Math.Min(frame.Width, frame.Height) * (IsPortrait(frame) ? PORTRAIT_WORDS : 1);

    /// <summary>True for a picture clearly taller than it is wide: a phone's.</summary>
    private static bool IsPortrait(SKRectI frame) => frame.Height > frame.Width * PORTRAIT_RATIO;

    /// <summary>The room above words at the top: on a phone, clear of the strip its app keeps there.</summary>
    private static float TopRoom(SKRectI frame, float wide) => IsPortrait(frame) ? Math.Max(wide, frame.Height * PORTRAIT_TOP) : wide;

    /// <summary>The room under words at the bottom: on a phone, clear of the name and words its app lays over the video there.</summary>
    private static float BottomRoom(SKRectI frame, float wide) => IsPortrait(frame) ? Math.Max(wide, frame.Height * PORTRAIT_BOTTOM) : wide;

    /// <summary>The colour a caption's words take.</summary>
    public static SKColor ColorOf(CaptionColor color) => color switch
    {
        CaptionColor.Yellow => new SKColor(0xFF, 0xD2, 0x3F),
        CaptionColor.Blue => new SKColor(0x5E, 0xA8, 0xFF),
        CaptionColor.Green => new SKColor(0x3C, 0xD8, 0x8C),
        CaptionColor.Pink => new SKColor(0xFF, 0x5C, 0x8A),
        _ => SKColors.White
    };

    /// <summary>The colour of a caption's bar or strip: white words keep the editor's blue.</summary>
    private static SKColor AccentOf(CaptionColor color) => color == CaptionColor.White ? _cardAccent : ColorOf(color);

    /// <summary>Dark words on a light colour, white on a dark one.</summary>
    private static SKColor WordsOn(SKColor background) =>
        ((0.299 * background.Red) + (0.587 * background.Green) + (0.114 * background.Blue)) > LIGHT_BACKGROUND ? _darkWords : SKColors.White;

    private static SKImageFilter PanelShadow(float size) =>
        SKImageFilter.CreateDropShadow(0, size * SHADOW_OFFSET, size * SHADOW_BLUR, size * SHADOW_BLUR, _shadow);

    private static SKImageFilter WordShadow(float size) =>
        SKImageFilter.CreateDropShadow(0, size * SHADOW_OFFSET, size * SHADOW_BLUR, size * SHADOW_BLUR, _shadow);

    private static float StatementSizeOf(CaptionSize size) => size switch
    {
        CaptionSize.Small => SMALL_STATEMENT,
        CaptionSize.Large => LARGE_STATEMENT,
        _ => MEDIUM_STATEMENT
    };
    /// <summary>The typeface for <paramref name="font"/>: bold, from the first of its families this computer has.</summary>
    internal static SKTypeface TypefaceOf(CaptionFont font) => _captionTypefaces.GetOrAdd(font, static face =>
    {
        var bold = face == CaptionFont.Poster ? new SKFontStyle(SKFontStyleWeight.Black, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright) : SKFontStyle.Bold;
        foreach (var family in _fontFamilies.GetValueOrDefault(face) ?? [])
        {
            if (SKFontManager.Default.MatchFamily(family, bold) is { } typeface)
            {
                return typeface;
            }
        }

        // None of its families here (a bare Linux has few): the plain face drawn so the lettering still looks its own,
        // never the same as Clean.
        var (fallbackWeight, fallbackWidth) = _fallbackStyles.GetValueOrDefault(face, (SKFontStyleWeight.Bold, SKFontStyleWidth.Normal));
        var fallback = new SKFontStyle(fallbackWeight, fallbackWidth, SKFontStyleSlant.Upright);
        return SKTypeface.FromFamilyName(null, fallback) ?? SKTypeface.Default;
    });

    /// <summary>Words in a bold font of <paramref name="size"/>, made smaller (then cut short) to fit across <paramref name="room"/>.</summary>
    internal static (string Text, SKFont Font) Fitted(string text, float size, float room, CaptionFont face = CaptionFont.Clean)
    {
        SKFont font = new(TypefaceOf(face), size) { Subpixel = true, Edging = SKFontEdging.Antialias };
        var width = font.MeasureText(text);
        if (width > room && width > 0)
        {
            font.Size = Math.Max(MIN_CAPTION_PIXELS, size * Math.Max(0.1f, room / width));

            // Text does not measure exactly in proportion to its size: a hair too wide still shrinks, it is not cut short.
            while (font.MeasureText(text) > room && font.Size > MIN_CAPTION_PIXELS)
            {
                font.Size = Math.Max(MIN_CAPTION_PIXELS, font.Size * SHRINK_STEP_FINE);
            }

            while (font.MeasureText(text) > room && text.Length > 1)
            {
                text = text[..^2].TrimEnd() + ELLIPSIS;
            }
        }

        return (text, font);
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

    /// <summary>The part of the source picture <see cref="FrameOf"/> covers: the crop, or all of it.</summary>
    private static PictureRect RegionOf(PictureMoment moment) => moment.Looks.Crop ?? PictureRect.Whole;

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

    /// <summary>A card laid out on a frame: its title and second line with their fonts and starts, the accent bar, and all of it together.</summary>
    private sealed record StyledPanel(SKRect Rect, SKColor Color, float Corner);

    private sealed record StyledRun(string Text, SKFont Font, SKPoint Origin, SKColor Color, bool Outlined);

    /// <summary>A styled caption laid out: its panels, its runs of words, all of it together, and whether it casts a shadow.</summary>
    private sealed record StyledLayout(IReadOnlyList<StyledPanel> Panels, IReadOnlyList<StyledRun> Runs, SKRect Block, bool Shadow) : IDisposable
    {
        public void Dispose()
        {
            foreach (var run in Runs)
            {
                run.Font.Dispose();
            }
        }
    }

    private sealed record CardLayout(
        string TitleText, SKFont Title, SKPoint TitleOrigin, string SubtitleText, SKFont Subtitle, SKPoint SubtitleOrigin, SKRect Bar, SKRect Block);

    private static void CopyRegion(byte[] source, int sourceStride, int x, int y, int width, int height, byte[] target, int targetStride)
    {
        var rowBytes = width * BGRA_BYTES_PER_PIXEL;
        for (var row = 0; row < height; row++)
        {
            Buffer.BlockCopy(source, ((y + row) * sourceStride) + (x * BGRA_BYTES_PER_PIXEL), target, row * targetStride, rowBytes);
        }
    }
}
