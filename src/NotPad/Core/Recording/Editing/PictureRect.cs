namespace NotPad.Core.Recording.Editing;

/// <summary>
/// A rectangle on the picture as fractions of its width and height, 0 to 1 from the top left: the same box whatever
/// size the picture is shown or saved at.
/// </summary>
internal readonly record struct PictureRect(double X, double Y, double Width, double Height)
{
    /// <summary>The smallest side a box may have, as a fraction of the picture: small enough for one word, never a speck.</summary>
    public const double MIN_SIDE = 0.02;

    /// <summary>The whole picture.</summary>
    public static PictureRect Whole { get; } = new(0, 0, 1, 1);

    public double Right => X + Width;

    public double Bottom => Y + Height;

    /// <summary>True when this is the whole picture, near enough that no pixel would change.</summary>
    public bool IsWhole => X <= 0.0005 && Y <= 0.0005 && Right >= 0.9995 && Bottom >= 0.9995;

    /// <summary>
    /// The box between two corners in any order, cut off at the picture's edges, and at least <see cref="MIN_SIDE"/>
    /// each way.
    /// </summary>
    public static PictureRect FromCorners(double x1, double y1, double x2, double y2)
    {
        var (left, right) = (Math.Clamp(Math.Min(x1, x2), 0, 1), Math.Clamp(Math.Max(x1, x2), 0, 1));
        var (top, bottom) = (Math.Clamp(Math.Min(y1, y2), 0, 1), Math.Clamp(Math.Max(y1, y2), 0, 1));
        return new PictureRect(left, top, right - left, bottom - top).Inside();
    }

    /// <summary>This box made legal: at least <see cref="MIN_SIDE"/> each way, no bigger than the picture, and inside it.</summary>
    public PictureRect Inside()
    {
        var width = Math.Clamp(double.IsFinite(Width) ? Width : 1, MIN_SIDE, 1);
        var height = Math.Clamp(double.IsFinite(Height) ? Height : 1, MIN_SIDE, 1);
        var x = Math.Clamp(double.IsFinite(X) ? X : 0, 0, 1 - width);
        var y = Math.Clamp(double.IsFinite(Y) ? Y : 0, 0, 1 - height);
        return new PictureRect(x, y, width, height);
    }

    /// <summary>
    /// The largest box of <paramref name="pixelRatio"/> (width over height, in pixels) that fits inside this one, centred
    /// on it, for a picture of <paramref name="pictureAspect"/> (its width over its height).
    /// </summary>
    public PictureRect FitRatio(double pixelRatio, double pictureAspect)
    {
        if (pixelRatio <= 0 || pictureAspect <= 0 || !double.IsFinite(pixelRatio) || !double.IsFinite(pictureAspect))
        {
            return this;
        }

        // In fractions a box of pixel ratio r has width / height = r / aspect.
        var wanted = pixelRatio / pictureAspect;
        var width = Width;
        var height = width / wanted;
        if (height > Height)
        {
            height = Height;
            width = height * wanted;
        }

        return new PictureRect(X + ((Width - width) / 2), Y + ((Height - height) / 2), width, height).Inside();
    }

    /// <summary>
    /// This box in whole pixels of a <paramref name="pictureWidth"/> by <paramref name="pictureHeight"/> picture, inside
    /// it; <paramref name="even"/> rounds every edge to an even pixel, as a video encoder needs.
    /// </summary>
    public (int X, int Y, int Width, int Height) ToPixels(int pictureWidth, int pictureHeight, bool even)
    {
        var step = even ? 2 : 1;
        var left = Snap(X * pictureWidth, step);
        var top = Snap(Y * pictureHeight, step);
        var right = Snap(Right * pictureWidth, step);
        var bottom = Snap(Bottom * pictureHeight, step);
        var maxWidth = pictureWidth - (pictureWidth % step);
        var maxHeight = pictureHeight - (pictureHeight % step);
        right = Math.Clamp(right, step, Math.Max(step, maxWidth));
        bottom = Math.Clamp(bottom, step, Math.Max(step, maxHeight));
        left = Math.Clamp(left, 0, right - step);
        top = Math.Clamp(top, 0, bottom - step);
        return (left, top, right - left, bottom - top);
    }

    private static int Snap(double value, int step) => (int)Math.Round(value / step, MidpointRounding.AwayFromZero) * step;
}
