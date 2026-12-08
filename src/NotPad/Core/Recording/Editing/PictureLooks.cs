namespace NotPad.Core.Recording.Editing;

/// <summary>How a hidden area is hidden.</summary>
internal enum HideStyle
{
    /// <summary>Blurred past reading, the colours still there.</summary>
    Blur,

    /// <summary>Covered with a solid black box.</summary>
    Solid,
}

/// <summary>Where on the picture a caption sits.</summary>
internal enum CaptionPlacement
{
    Top,
    Middle,
    Bottom,
}

/// <summary>How big a caption's words are, against the picture's height.</summary>
internal enum CaptionSize
{
    Small,
    Medium,
    Large,
}

/// <summary>A box on the picture hidden over <paramref name="Shown"/> (source time), for privacy.</summary>
/// <param name="Id">Which one it is, so it can be moved or removed whatever else has changed.</param>
/// <param name="Area">Where, as fractions of the picture.</param>
/// <param name="Style">Blurred or covered.</param>
/// <param name="Shown">When, in source time; the parts of it that are cut simply never show.</param>
internal sealed record HiddenArea(Guid Id, PictureRect Area, HideStyle Style, TimeRange Shown);

/// <summary>Words over the picture over <paramref name="Shown"/> (source time).</summary>
internal sealed record Caption(Guid Id, string Text, CaptionPlacement Placement, CaptionSize Size, TimeRange Shown);

/// <summary>
/// What a save does to the picture besides cutting it: hidden areas, a crop, captions and fades. Immutable, like the
/// edit it belongs to; every change returns a new one.
/// </summary>
/// <remarks>
/// Hidden areas are in the source picture's fractions and are applied before the crop; captions are placed on the
/// cropped picture. Fades are in result time: from black over the result's first moments, to black over its last.
/// </remarks>
internal sealed class PictureLooks
{
    /// <summary>The longest a caption may be: one line of words, not a paragraph.</summary>
    public const int MAX_CAPTION_LENGTH = 120;

    /// <summary>How long a fade lasts, unless the result is so short that it would take more than a third of it.</summary>
    public const long FADE_MS = 1_000;

    internal const string EMPTY_CAPTION_MESSAGE = "Type the words to show first.";

    private PictureLooks(IReadOnlyList<HiddenArea> hidden, PictureRect? crop, IReadOnlyList<Caption> captions, bool fadeIn, bool fadeOut)
    {
        Hidden = hidden;
        Crop = crop is { } rect && !rect.IsWhole ? rect.Inside() : null;
        Captions = captions;
        FadeIn = fadeIn;
        FadeOut = fadeOut;
    }

    /// <summary>Nothing done to the picture.</summary>
    public static PictureLooks None { get; } = new([], null, [], fadeIn: false, fadeOut: false);

    public IReadOnlyList<HiddenArea> Hidden { get; }

    /// <summary>The part of the picture kept, or null for all of it.</summary>
    public PictureRect? Crop { get; }

    public IReadOnlyList<Caption> Captions { get; }

    public bool FadeIn { get; }

    public bool FadeOut { get; }

    /// <summary>True when nothing is done to the picture, so a save can copy it as it is.</summary>
    public bool IsEmpty => Hidden.Count == 0 && Crop == null && Captions.Count == 0 && !FadeIn && !FadeOut;

    /// <summary>True when this and <paramref name="other"/> do the same to the picture.</summary>
    public bool IsSame(PictureLooks other) =>
        ReferenceEquals(this, other)
        || (Hidden.SequenceEqual(other.Hidden) && Crop == other.Crop && Captions.SequenceEqual(other.Captions)
            && FadeIn == other.FadeIn && FadeOut == other.FadeOut);

    /// <summary>Adds <paramref name="area"/>, or puts it in place of the one with its id.</summary>
    public PictureLooks WithHidden(HiddenArea area) =>
        new([.. Replace(Hidden, area, item => item.Id)], Crop, Captions, FadeIn, FadeOut);

    public PictureLooks WithoutHidden(Guid id) => new([.. Hidden.Where(item => item.Id != id)], Crop, Captions, FadeIn, FadeOut);

    /// <summary>Keeps only <paramref name="crop"/> of the picture; null (or the whole picture) keeps all of it.</summary>
    public PictureLooks WithCrop(PictureRect? crop) => new(Hidden, crop, Captions, FadeIn, FadeOut);

    /// <summary>Adds <paramref name="caption"/>, or puts it in place of the one with its id.</summary>
    /// <exception cref="RecordingEditException">It has no words.</exception>
    public PictureLooks WithCaption(Caption caption)
    {
        var text = CleanCaption(caption.Text);
        if (text.Length == 0)
        {
            throw new RecordingEditException(EMPTY_CAPTION_MESSAGE);
        }

        return new PictureLooks(Hidden, Crop, [.. Replace(Captions, caption with { Text = text }, item => item.Id)], FadeIn, FadeOut);
    }

    public PictureLooks WithoutCaption(Guid id) => new(Hidden, Crop, [.. Captions.Where(item => item.Id != id)], FadeIn, FadeOut);

    public PictureLooks WithFades(bool fadeIn, bool fadeOut) => new(Hidden, Crop, Captions, fadeIn, fadeOut);

    /// <summary>The hidden areas showing at <paramref name="sourceMs"/>.</summary>
    public IEnumerable<HiddenArea> HiddenAt(long sourceMs) => Hidden.Where(item => item.Shown.Contains(sourceMs));

    /// <summary>The captions showing at <paramref name="sourceMs"/>.</summary>
    public IEnumerable<Caption> CaptionsAt(long sourceMs) => Captions.Where(item => item.Shown.Contains(sourceMs));

    /// <summary>How long each fade lasts in a result <paramref name="resultDurationMs"/> long: a second, or a third of a short one.</summary>
    public static long FadeLengthMs(long resultDurationMs) => Math.Max(0, Math.Min(FADE_MS, resultDurationMs / 3));

    /// <summary>
    /// How much of the picture shows at <paramref name="resultMs"/> of the result: 1 in full, 0 black, between while
    /// fading. A moment that is not in the result (null) shows in full.
    /// </summary>
    public double LevelAt(long? resultMs, long resultDurationMs)
    {
        var length = FadeLengthMs(resultDurationMs);
        if (resultMs is not { } at || length <= 0)
        {
            return 1;
        }

        var level = 1d;
        if (FadeIn)
        {
            level = Math.Min(level, (double)at / length);
        }

        if (FadeOut)
        {
            level = Math.Min(level, (double)(resultDurationMs - at) / length);
        }

        return Math.Clamp(level, 0, 1);
    }

    /// <summary>A caption's words as they are shown: one line, trimmed, at most <see cref="MAX_CAPTION_LENGTH"/> long.</summary>
    public static string CleanCaption(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var oneLine = string.Join(' ', text.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return oneLine.Length <= MAX_CAPTION_LENGTH ? oneLine : oneLine[..MAX_CAPTION_LENGTH].TrimEnd();
    }

    private static List<T> Replace<T>(IReadOnlyList<T> items, T item, Func<T, Guid> idOf)
    {
        List<T> result = [.. items];
        var index = result.FindIndex(existing => idOf(existing) == idOf(item));
        if (index >= 0)
        {
            result[index] = item;
        }
        else
        {
            result.Add(item);
        }

        return result;
    }
}
