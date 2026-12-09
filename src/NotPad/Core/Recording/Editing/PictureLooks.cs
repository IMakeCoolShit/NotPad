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

/// <summary>Whether words are a caption over the picture or a whole-picture card, such as a title, and what is behind a card.</summary>
internal enum CaptionCard
{
    /// <summary>Words on a dark box over the picture.</summary>
    None,

    /// <summary>A card filling the picture: a plain dark background with big words in the middle.</summary>
    Solid,

    /// <summary>A card over the picture blurred and darkened, with big words in the middle.</summary>
    Blurred,

    /// <summary>
    /// Not a card: a bold headline with a smaller second line under it, on a dark panel with a coloured bar, over the
    /// picture at its place, like a title in a TV programme.
    /// </summary>
    Headline,

    /// <summary>A name with what they do under it, on two panels to the lower left, as a TV programme names someone.</summary>
    LowerThird,

    /// <summary>Words outlined in black and no box, low across the picture, like film subtitles; long words take two lines.</summary>
    Subtitle,

    /// <summary>Huge outlined words across the middle of the picture, for the one thing to remember; a smaller line under them.</summary>
    Statement,

    /// <summary>A small coloured tag in capitals at the picture's left edge, such as NEW or STEP 2.</summary>
    Label,
}

/// <summary>A caption's colour: its words, or its bar and panels for a styled one. White keeps the editor's own blue bars.</summary>
internal enum CaptionColor
{
    White,
    Yellow,
    Blue,
    Green,
    Pink,
}

/// <summary>The lettering words are set in: each a family most computers have, with others like it to fall back on.</summary>
internal enum CaptionFont
{
    /// <summary>A plain bold sans-serif, the system's own: clear at any size.</summary>
    Clean,

    /// <summary>A very heavy, narrow sans-serif, like a poster's or a thumbnail's.</summary>
    Poster,

    /// <summary>A bold serif, like a book's or a magazine's title.</summary>
    Classic,

    /// <summary>A bold typewriter face, every letter the same width, like code on a screen.</summary>
    Typewriter,

    /// <summary>A rounded, friendly sans-serif.</summary>
    Friendly,
}

/// <summary>A box on the picture hidden over <paramref name="Shown"/> (timeline time), for privacy.</summary>
/// <param name="Id">Which one it is, so it can be moved or removed whatever else has changed.</param>
/// <param name="Area">Where, as fractions of the picture.</param>
/// <param name="Style">Blurred or covered.</param>
/// <param name="Shown">
/// When, in timeline (result) time, as an item on the Effects track: it stays there whatever is done to the video clips
/// under it; past the video's end it does not show.
/// </param>
internal sealed record HiddenArea(Guid Id, PictureRect Area, HideStyle Style, TimeRange Shown);

/// <summary>Words over the picture over <paramref name="Shown"/> (timeline time), as an item on the Text track.</summary>
/// <param name="Card">A caption, or a card filling the picture (a title or end card); a card ignores place and size.</param>
/// <param name="Subtitle">A card's smaller second line, or empty.</param>
/// <param name="Color">The words' colour, or the bar's and panels' for a styled caption.</param>
/// <param name="Outlined">Words outlined with a shadow instead of on a box, or panels with a shadow under them.</param>
/// <param name="Font">The lettering the words are set in.</param>
/// <param name="Shadow">
/// A soft shadow under the words or their panels, as chosen in the Inspector; null (as kept by older NotPads) for what
/// the style does, see <see cref="CastsShadow"/>.
/// </param>
internal sealed record Caption(
    Guid Id,
    string Text,
    CaptionPlacement Placement,
    CaptionSize Size,
    TimeRange Shown,
    LookMotion Motion = default,
    CaptionCard Card = CaptionCard.None,
    string Subtitle = "",
    CaptionColor Color = CaptionColor.White,
    bool Outlined = false,
    CaptionFont Font = CaptionFont.Clean,
    bool? Shadow = null)
{
    /// <summary>
    /// True when it casts a soft shadow: as <see cref="Shadow"/> says once it has been chosen, else as its style has it
    /// (outlined words and statements cast one, words on a box do not).
    /// </summary>
    public bool CastsShadow => Shadow ?? (Outlined || Card == CaptionCard.Statement);

    /// <summary>True for plain words, which can be outlined instead of sitting on a box.</summary>
    public bool CanOutline => Card == CaptionCard.None;

    /// <summary>True for a card filling the picture (a title or end card), with a background of its own.</summary>
    public bool IsCard => Card is CaptionCard.Solid or CaptionCard.Blurred;

    /// <summary>True for a headline over the picture: big words and a second line on a panel.</summary>
    public bool IsHeadline => Card == CaptionCard.Headline;

    /// <summary>True when it has a second line to show: a card, a headline, a lower third or a statement.</summary>
    public bool HasSubtitle => Card is not (CaptionCard.None or CaptionCard.Subtitle or CaptionCard.Label);

    /// <summary>True for one of the styles laid out from parts (lower third, subtitle, statement, label), or outlined words.</summary>
    public bool IsStyled => Card is CaptionCard.LowerThird or CaptionCard.Subtitle or CaptionCard.Statement or CaptionCard.Label
        || (Card == CaptionCard.None && Outlined);
}

/// <summary>What a mark drawn to draw attention looks like.</summary>
internal enum MarkShape
{
    /// <summary>An arrow from one corner of its box to the opposite one, pointing at something.</summary>
    Arrow,

    /// <summary>A rectangle's outline around something.</summary>
    Box,
}

/// <summary>Which corner of its box an arrow points at; its tail is the opposite corner.</summary>
internal enum ArrowTip
{
    TopLeft,
    TopRight,
    BottomLeft,
    BottomRight,
}

/// <summary>A mark's colour: a few that stand out on any screen.</summary>
internal enum MarkColor
{
    Red,
    Yellow,
    Green,
    Blue,
    White,
}

/// <summary>How thick a mark's lines are, against the picture's height.</summary>
internal enum MarkThickness
{
    Thin,
    Medium,
    Thick,
}

/// <summary>
/// An arrow or a box outline drawn on the picture over <paramref name="Shown"/> (timeline time), to draw attention to
/// something. Drawn under any zoom, so it stays on what it points at.
/// </summary>
/// <param name="Area">Its box, as fractions of the source picture: the outline, or the arrow's corners.</param>
/// <param name="Tip">Where an arrow points; a box ignores it.</param>
internal sealed record PictureMark(
    Guid Id, MarkShape Shape, PictureRect Area, ArrowTip Tip, MarkColor Color, MarkThickness Thickness, TimeRange Shown, LookMotion Motion = default);

/// <summary>
/// A close-up: over <paramref name="Shown"/> (timeline time) the result eases in to fill the picture with
/// <paramref name="Area"/>, and eases back out at its end.
/// </summary>
/// <param name="Area">
/// What fills the picture, as fractions of the source picture. Kept to the shape of the (cropped) picture, so nothing
/// is stretched.
/// </param>
/// <param name="EndArea">
/// Where the camera glides to while the close-up is on, easing from <paramref name="Area"/> to it between easing in and
/// easing out: a pan, or a slow push in or out. Null holds still on <paramref name="Area"/>.
/// </param>
internal sealed record PictureZoom(Guid Id, PictureRect Area, TimeRange Shown, PictureRect? EndArea = null)
{
    /// <summary>True when the camera moves while the close-up is on.</summary>
    public bool Moves => EndArea is { } end && end != Area;
}

/// <summary>
/// Where a phone's or a square's frame is aimed, from <paramref name="AtMs"/> (source time) on: its middle across the
/// picture as it shows (after the crop and any close-up), as a share of its width. It holds to the end of its part;
/// between two in the same part the frame glides from one to the other.
/// </summary>
internal sealed record FrameAim(Guid Id, long AtMs, double X);

/// <summary>
/// What a save does to the picture besides cutting it: hidden areas, a crop, marks, close-ups, captions and fades.
/// Immutable, like the edit it belongs to; every change returns a new one.
/// </summary>
/// <remarks>
/// Hidden areas and marks are in the source picture's fractions; hidden areas are applied before the crop, marks after
/// it and before a close-up, so a mark stays on what it points at. Captions are placed on the cropped picture after a
/// close-up, so they stay put. Fades and close-ups run in result time.
/// <para>
/// Captions, hidden areas, marks and close-ups are timeline items, as on the Text and Effects tracks of CapCut or
/// Premiere: each keeps its own start and length in result time whatever is trimmed, split, deleted, moved or sped up
/// on the video track under it (<see cref="EditDecisionList.LookInResult"/>). Only the frame's aims, which belong to
/// the video, are in source time.
/// </para>
/// </remarks>
internal sealed class PictureLooks
{
    /// <summary>The longest a caption may be: one line of words, not a paragraph.</summary>
    public const int MAX_CAPTION_LENGTH = 120;

    /// <summary>How long a fade lasts, unless the result is so short that it would take more than a third of it.</summary>
    public const long FADE_MS = 1_000;

    /// <summary>The shortest whole-video fade that can be asked for.</summary>
    public const long MIN_FADE_MS = 250;

    /// <summary>The longest whole-video fade that can be asked for.</summary>
    public const long MAX_FADE_MS = 5_000;

    /// <summary>How long a close-up takes to ease in, and out again, unless it is too short for that.</summary>
    public const long ZOOM_EASE_MS = 400;

    /// <summary>How near a cut a close-up must start or end to be held across it: within about half a frame.</summary>
    public const long ZOOM_ON_CUT_MS = 20;

    /// <summary>How near two close-ups' framings must be, as shares of the frame, to count as one camera position.</summary>
    private const double SAME_FRAMING = 0.002;

    /// <summary>Mixed into an id to make the ids of the stretches an older item over moved parts is split into.</summary>
    private const byte STRETCH_ID_SALT = 0x5A;

    /// <summary>The closest a close-up goes: a tenth of the picture across, ten times as big.</summary>
    public const double MIN_ZOOM_SIDE = 0.1;

    /// <summary>The room left round a mark a close-up takes in, as a share of the picture.</summary>
    private const double MARK_ROOM = 0.02;

    /// <summary>How long a title or end card shows, unless the result is shorter.</summary>
    public const long CARD_MS = 3_000;

    /// <summary>How long a card's background takes to come and go where it meets the picture.</summary>
    public const long CARD_FADE_MS = 500;

    internal const string EMPTY_CAPTION_MESSAGE = "Type the words to show first.";
    internal const string ZOOM_OVERLAP_MESSAGE = "Another zoom already covers part of that time. Pick a different stretch, or remove that zoom first.";

    private PictureLooks(
        IReadOnlyList<HiddenArea> hidden,
        PictureRect? crop,
        IReadOnlyList<Caption> captions,
        bool fadeIn,
        bool fadeOut,
        IReadOnlyList<PictureMark> marks,
        IReadOnlyList<PictureZoom> zooms,
        long fadeMs = FADE_MS,
        IReadOnlyList<FrameAim>? aims = null)
    {
        Hidden = hidden;
        FadeMs = Math.Clamp(fadeMs, MIN_FADE_MS, MAX_FADE_MS);
        Crop = crop is { } rect && !rect.IsWhole ? rect.Inside() : null;
        Captions = captions;
        FadeIn = fadeIn;
        FadeOut = fadeOut;
        Marks = marks;
        Zooms = zooms;
        Aims = aims ?? [];
    }

    /// <summary>Nothing done to the picture.</summary>
    public static PictureLooks None { get; } = new([], null, [], fadeIn: false, fadeOut: false, [], []);

    public IReadOnlyList<HiddenArea> Hidden { get; }

    /// <summary>The part of the picture kept, or null for all of it.</summary>
    public PictureRect? Crop { get; }

    public IReadOnlyList<Caption> Captions { get; }

    public bool FadeIn { get; }

    public bool FadeOut { get; }

    /// <summary>How long the fades in and out last, unless the result is too short for that.</summary>
    public long FadeMs { get; }

    /// <summary>Arrows and box outlines drawing attention to things.</summary>
    public IReadOnlyList<PictureMark> Marks { get; }

    /// <summary>Close-ups, never two at once.</summary>
    public IReadOnlyList<PictureZoom> Zooms { get; }

    /// <summary>Where a phone's or a square's frame is aimed, in time order; only a save for one of those shapes uses them.</summary>
    public IReadOnlyList<FrameAim> Aims { get; }

    /// <summary>Where the last caption, hidden area, mark or close-up ends on the timeline; 0 with none.</summary>
    public long TimelineEndMs =>
        Captions.Select(item => item.Shown.EndMs)
            .Concat(Hidden.Select(item => item.Shown.EndMs))
            .Concat(Marks.Select(item => item.Shown.EndMs))
            .Concat(Zooms.Select(item => item.Shown.EndMs))
            .DefaultIfEmpty(0)
            .Max();

    /// <summary>True when nothing is done to the picture, so a save can copy it as it is.</summary>
    public bool IsEmpty =>
        Hidden.Count == 0 && Crop == null && Captions.Count == 0 && !FadeIn && !FadeOut && Marks.Count == 0 && Zooms.Count == 0;

    /// <summary>True when this and <paramref name="other"/> do the same to the picture.</summary>
    public bool IsSame(PictureLooks other) =>
        ReferenceEquals(this, other)
        || (Hidden.SequenceEqual(other.Hidden) && Crop == other.Crop && Captions.SequenceEqual(other.Captions)
            && FadeIn == other.FadeIn && FadeOut == other.FadeOut && FadeMs == other.FadeMs && Marks.SequenceEqual(other.Marks) && Zooms.SequenceEqual(other.Zooms)
            && Aims.SequenceEqual(other.Aims));

    /// <summary>Adds <paramref name="area"/>, or puts it in place of the one with its id.</summary>
    public PictureLooks WithHidden(HiddenArea area) => Copy(hidden: [.. Replace(Hidden, area, item => item.Id)]);

    public PictureLooks WithoutHidden(Guid id) => Copy(hidden: [.. Hidden.Where(item => item.Id != id)]);

    /// <summary>Keeps only <paramref name="crop"/> of the picture; null (or the whole picture) keeps all of it.</summary>
    public PictureLooks WithCrop(PictureRect? crop) => new(Hidden, crop, Captions, FadeIn, FadeOut, Marks, Zooms, FadeMs, Aims);

    /// <summary>Adds <paramref name="aim"/>, or puts it in place of the one with its id; its place is kept inside the picture.</summary>
    public PictureLooks WithAim(FrameAim aim) =>
        Copy(aims: [.. Replace(Aims, aim with { X = Math.Clamp(double.IsFinite(aim.X) ? aim.X : 0.5, 0, 1) }, item => item.Id).OrderBy(item => item.AtMs)]);

    public PictureLooks WithoutAim(Guid id) => Copy(aims: [.. Aims.Where(item => item.Id != id)]);

    /// <summary>Adds <paramref name="mark"/>, or puts it in place of the one with its id.</summary>
    public PictureLooks WithMark(PictureMark mark) => Copy(marks: [.. Replace(Marks, mark with { Area = mark.Area.Inside() }, item => item.Id)]);

    public PictureLooks WithoutMark(Guid id) => Copy(marks: [.. Marks.Where(item => item.Id != id)]);

    /// <summary>Adds <paramref name="zoom"/>, or puts it in place of the one with its id.</summary>
    /// <exception cref="RecordingEditException">Another close-up shows over part of the same time.</exception>
    public PictureLooks WithZoom(PictureZoom zoom)
    {
        if (Zooms.Any(other => other.Id != zoom.Id && other.Shown.StartMs < zoom.Shown.EndMs && zoom.Shown.StartMs < other.Shown.EndMs))
        {
            throw new RecordingEditException(ZOOM_OVERLAP_MESSAGE);
        }

        var fitted = zoom with { Area = zoom.Area.Inside(), EndArea = zoom.EndArea is { } end && end.Inside() != zoom.Area.Inside() ? end.Inside() : null };
        return Copy(zooms: [.. Replace(Zooms, fitted, item => item.Id).OrderBy(item => item.Shown.StartMs)]);
    }

    public PictureLooks WithoutZoom(Guid id) => Copy(zooms: [.. Zooms.Where(item => item.Id != id)]);

    /// <summary>
    /// The same looks with every frame aim moved by <paramref name="map"/> (source time to source time); one whose time
    /// maps to nothing (null) is dropped. The Text and Effects items are in timeline time and stay where they are.
    /// </summary>
    public PictureLooks RetimedAims(Func<TimeRange, TimeRange?> map) => Copy(
        aims: [.. Aims.Select(item => map(new TimeRange(item.AtMs, item.AtMs + 1)) is { } at ? item with { AtMs = at.StartMs } : null).OfType<FrameAim>().OrderBy(item => item.AtMs)]);

    /// <summary>
    /// Looks kept by an older NotPad, whose Text and Effects items were in source time, moved to timeline time through
    /// <paramref name="edits"/> (the edit they were kept with), so each shows exactly where it showed then: an item over
    /// a cut runs on over the join; one over parts moved apart becomes one item for each stretch it showed in, the first
    /// keeping its id; one wholly cut away, which showed nowhere, is dropped. A close-up ran from its first moment to its
    /// last, so it stays one. The frame's aims stay in source time.
    /// </summary>
    internal PictureLooks InTimelineTime(EditDecisionList edits)
    {
        List<T> Spread<T>(IEnumerable<T> items, Func<T, TimeRange> shownOf, Func<T, Guid, TimeRange, T> placed, Func<T, Guid> idOf)
        {
            List<T> result = [];
            foreach (var item in items)
            {
                var stretches = edits.InResult(shownOf(item));
                for (var index = 0; index < stretches.Count; index++)
                {
                    result.Add(placed(item, index == 0 ? idOf(item) : StretchId(idOf(item), index), stretches[index]));
                }
            }

            return result;
        }

        List<PictureZoom> zooms = [];
        foreach (var zoom in Zooms)
        {
            if (edits.InResult(zoom.Shown) is { Count: > 0 } stretches)
            {
                zooms.Add(zoom with { Shown = new TimeRange(stretches[0].StartMs, stretches[^1].EndMs) });
            }
        }

        return Copy(
            hidden: Spread(Hidden, item => item.Shown, (item, id, shown) => item with { Id = id, Shown = shown }, item => item.Id),
            captions: Spread(Captions, item => item.Shown, (item, id, shown) => item with { Id = id, Shown = shown }, item => item.Id),
            marks: Spread(Marks, item => item.Shown, (item, id, shown) => item with { Id = id, Shown = shown }, item => item.Id),
            zooms: [.. zooms.OrderBy(item => item.Shown.StartMs)]);
    }

    /// <summary>The id of stretch <paramref name="index"/> (1 on) of an item split by <see cref="InTimelineTime"/>: the same every load.</summary>
    private static Guid StretchId(Guid id, int index)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes);
        bytes[14] ^= STRETCH_ID_SALT;
        bytes[15] ^= (byte)index;
        return new Guid(bytes);
    }

    /// <summary>Looks put back together from their parts, as a saved project holds them.</summary>
    internal static PictureLooks Restore(
        IReadOnlyList<HiddenArea> hidden,
        PictureRect? crop,
        IReadOnlyList<Caption> captions,
        bool fadeIn,
        bool fadeOut,
        IReadOnlyList<PictureMark> marks,
        IReadOnlyList<PictureZoom> zooms,
        long fadeMs,
        IReadOnlyList<FrameAim>? aims = null) =>
        new(hidden, crop, captions, fadeIn, fadeOut, marks, [.. zooms.OrderBy(item => item.Shown.StartMs)], fadeMs, [.. (aims ?? []).OrderBy(item => item.AtMs)]);

    /// <summary>The marks showing at <paramref name="resultMs"/> of the timeline.</summary>
    public IEnumerable<PictureMark> MarksAt(long resultMs) => Marks.Where(item => item.Shown.Contains(resultMs));

    /// <summary>Adds <paramref name="caption"/>, or puts it in place of the one with its id.</summary>
    /// <exception cref="RecordingEditException">It has no words.</exception>
    public PictureLooks WithCaption(Caption caption)
    {
        var text = CleanCaption(caption.Text);
        if (text.Length == 0)
        {
            throw new RecordingEditException(EMPTY_CAPTION_MESSAGE);
        }

        var subtitle = caption.HasSubtitle ? CleanCaption(caption.Subtitle) : string.Empty;
        return Copy(captions: [.. Replace(Captions, caption with { Text = text, Subtitle = subtitle }, item => item.Id)]);
    }

    public PictureLooks WithoutCaption(Guid id) => Copy(captions: [.. Captions.Where(item => item.Id != id)]);

    /// <summary>
    /// These looks with the captions and cards taken away (<paramref name="text"/>), and the hidden areas, arrows, boxes
    /// and close-ups (<paramref name="effects"/>); the crop, fades and aims stay.
    /// </summary>
    public PictureLooks Without(bool text, bool effects) => !text && !effects ? this : Copy(
        hidden: effects ? [] : null, captions: text ? [] : null, marks: effects ? [] : null, zooms: effects ? [] : null);

    public PictureLooks WithFades(bool fadeIn, bool fadeOut) => new(Hidden, Crop, Captions, fadeIn, fadeOut, Marks, Zooms, FadeMs, Aims);

    /// <summary>The same fades, lasting <paramref name="fadeMs"/> (kept within what can be asked for).</summary>
    public PictureLooks WithFadeLength(long fadeMs) => new(Hidden, Crop, Captions, FadeIn, FadeOut, Marks, Zooms, fadeMs, Aims);

    /// <summary>The hidden areas showing at <paramref name="resultMs"/> of the timeline.</summary>
    public IEnumerable<HiddenArea> HiddenAt(long resultMs) => Hidden.Where(item => item.Shown.Contains(resultMs));

    /// <summary>The captions showing at <paramref name="resultMs"/> of the timeline.</summary>
    public IEnumerable<Caption> CaptionsAt(long resultMs) => Captions.Where(item => item.Shown.Contains(resultMs));

    /// <summary>How long each fade lasts in a result <paramref name="resultDurationMs"/> long: <paramref name="fadeMs"/>, or a third of a short one.</summary>
    public static long FadeLengthMs(long resultDurationMs, long fadeMs = FADE_MS) => Math.Max(0, Math.Min(fadeMs, resultDurationMs / 3));

    /// <summary>
    /// How much of the picture shows at <paramref name="resultMs"/> of the result: 1 in full, 0 black, between while
    /// fading. A moment that is not in the result (null) shows in full.
    /// </summary>
    public double LevelAt(long? resultMs, long resultDurationMs)
    {
        var length = FadeLengthMs(resultDurationMs, FadeMs);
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

    /// <summary>
    /// The part of the frame (the picture as cropped) shown at <paramref name="resultMs"/>, as fractions of it: a square
    /// in fractions, so the frame's own shape is kept; null when no close-up is under way.
    /// </summary>
    public PictureRect? ZoomWindowAt(long? resultMs, EditDecisionList edits)
    {
        if (resultMs is not { } at || Zooms.Count == 0)
        {
            return null;
        }

        foreach (var zoom in Zooms)
        {
            if (ZoomTiming(zoom, edits) is not { } timing || at < timing.StartMs || at > timing.EndMs
                || (timing.EaseOutMs == 0 && at == timing.EndMs))
            {
                continue;
            }

            var amount = timing.AmountAt(at);
            if (amount <= 0)
            {
                return null;
            }

            var target = ZoomTargetAt(Framing(zoom), at, timing, Crop);
            var side = 1 + ((target.Width - 1) * amount);
            return new PictureRect(target.X * amount, target.Y * amount, side, side);
        }

        return null;
    }

    /// <summary>
    /// A close-up as it is filmed: its area (and end area) grown to take in each arrow or box drawn inside them while it
    /// runs, so a camera glide never cuts a mark in half. A mark elsewhere on the picture is left out of the shot.
    /// </summary>
    public PictureZoom Framing(PictureZoom zoom)
    {
        var area = zoom.Area;
        var endArea = zoom.EndArea;
        var reach = endArea is { } end ? Around(area, end) : area;
        foreach (var mark in Marks)
        {
            var (middleX, middleY) = (mark.Area.X + (mark.Area.Width / 2), mark.Area.Y + (mark.Area.Height / 2));
            if (mark.Shown.StartMs >= zoom.Shown.EndMs || zoom.Shown.StartMs >= mark.Shown.EndMs
                || middleX < reach.X || middleX > reach.Right || middleY < reach.Y || middleY > reach.Bottom)
            {
                continue;
            }

            var padded = PictureRect.FromCorners(
                Math.Max(0, mark.Area.X - MARK_ROOM), Math.Max(0, mark.Area.Y - MARK_ROOM), Math.Min(1, mark.Area.Right + MARK_ROOM), Math.Min(1, mark.Area.Bottom + MARK_ROOM));
            area = Around(area, padded);
            endArea = endArea is { } moving ? Around(moving, padded) : null;
        }

        return zoom with { Area = area, EndArea = endArea };
    }

    private static PictureRect Around(PictureRect a, PictureRect b) =>
        PictureRect.FromCorners(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.Right, b.Right), Math.Max(a.Bottom, b.Bottom));

    /// <summary>
    /// What a close-up fills the frame with at <paramref name="resultMs"/>: its area, or on the way to its end area,
    /// gliding (eased) between the end of its ease in and the start of its ease out.
    /// </summary>
    public static PictureRect ZoomTargetAt(PictureZoom zoom, long resultMs, ZoomTimes timing, PictureRect? crop)
    {
        var from = ZoomTarget(zoom.Area, crop);
        if (!zoom.Moves)
        {
            return from;
        }

        var to = ZoomTarget(zoom.EndArea!.Value, crop);
        var glide = Ease(Math.Clamp((resultMs - timing.StartMs - timing.EaseInMs) / (double)timing.GlideMs, 0, 1));
        return new PictureRect(
            from.X + ((to.X - from.X) * glide),
            from.Y + ((to.Y - from.Y) * glide),
            from.Width + ((to.Width - from.Width) * glide),
            from.Height + ((to.Height - from.Height) * glide));
    }

    /// <summary>
    /// When a close-up runs in the result: its own time, kept inside the result, and how long it takes to ease in and
    /// out. A close-up that starts on a cut is already close in on the cut's first frame, and one
    /// that ends on a cut stays close in to its last: easing out to the whole picture and back in around a cut made the
    /// picture pump at every plain cut. Null when it is wholly past the end.
    /// </summary>
    public static ZoomTimes? ZoomTiming(PictureZoom zoom, EditDecisionList edits)
    {
        if (edits.LookInResult(zoom.Shown) is not { } shown)
        {
            return null;
        }

        var (start, end) = (shown.StartMs, shown.EndMs);
        var ease = Math.Max(1, Math.Min(ZOOM_EASE_MS, (end - start) / 2));
        var (startsOnCut, endsOnCut) = (false, false);
        var pieces = edits.Pieces;
        for (var index = 1; index < pieces.Count; index++)
        {
            // A plain cut: the picture jumps to another moment. Across a transition both shots are on screen under one
            // camera, so each close-up still eases there.
            if (pieces[index - 1].Source.EndMs != pieces[index].Source.StartMs
                && Math.Abs(pieces[index - 1].ResultEndMs - pieces[index].ResultStartMs) < 1)
            {
                startsOnCut |= Math.Abs(pieces[index].ResultStartMs - start) <= ZOOM_ON_CUT_MS;
                endsOnCut |= Math.Abs(pieces[index - 1].ResultEndMs - end) <= ZOOM_ON_CUT_MS;
            }
        }

        // A close-up that takes over from another where it left off (the same framing, at the same moment) carries the
        // camera on: easing out to the whole picture and straight back in between them made the picture pump.
        var looks = edits.Looks;
        var framed = looks.Framing(zoom);
        foreach (var other in looks.Zooms)
        {
            if (other.Id == zoom.Id || edits.LookInResult(other.Shown) is not { } otherShown)
            {
                continue;
            }

            var neighbour = looks.Framing(other);
            startsOnCut |= Math.Abs(otherShown.EndMs - start) <= ZOOM_ON_CUT_MS && SameFraming(neighbour.EndArea ?? neighbour.Area, framed.Area, looks.Crop);
            endsOnCut |= Math.Abs(otherShown.StartMs - end) <= ZOOM_ON_CUT_MS && SameFraming(framed.EndArea ?? framed.Area, neighbour.Area, looks.Crop);
        }

        return new ZoomTimes(start, end, startsOnCut ? 0 : ease, endsOnCut ? 0 : ease);
    }

    /// <summary>True when two close-up areas fill the frame with the same part of the picture.</summary>
    private static bool SameFraming(PictureRect a, PictureRect b, PictureRect? crop)
    {
        var (first, second) = (ZoomTarget(a, crop), ZoomTarget(b, crop));
        return Math.Abs(first.X - second.X) < SAME_FRAMING && Math.Abs(first.Y - second.Y) < SAME_FRAMING && Math.Abs(first.Width - second.Width) < SAME_FRAMING;
    }

    /// <summary>
    /// What a close-up on <paramref name="area"/> (source fractions) fills the frame with, as fractions of the frame (the
    /// <paramref name="crop"/>'s part of the picture, or all of it): the smallest square in fractions around the area,
    /// no smaller than <see cref="MIN_ZOOM_SIDE"/>, inside the frame.
    /// </summary>
    public static PictureRect ZoomTarget(PictureRect area, PictureRect? crop)
    {
        var frame = crop ?? PictureRect.Whole;
        var x = (area.X - frame.X) / frame.Width;
        var y = (area.Y - frame.Y) / frame.Height;
        var width = area.Width / frame.Width;
        var height = area.Height / frame.Height;
        var side = Math.Clamp(Math.Max(width, height), MIN_ZOOM_SIDE, 1);
        var left = Math.Clamp(x + ((width - side) / 2), 0, 1 - side);
        var top = Math.Clamp(y + ((height - side) / 2), 0, 1 - side);
        return new PictureRect(left, top, side, side);
    }

    /// <summary><see cref="ZoomTarget"/> as source fractions again: what the box on the picture shows a close-up will fill it with.</summary>
    public static PictureRect ZoomArea(PictureRect drawn, PictureRect? crop)
    {
        var frame = crop ?? PictureRect.Whole;
        var target = ZoomTarget(drawn, crop);
        return new PictureRect(
            frame.X + (target.X * frame.Width), frame.Y + (target.Y * frame.Height), target.Width * frame.Width, target.Height * frame.Height);
    }

    /// <summary>
    /// How much of a card's background shows at <paramref name="resultMs"/> when the card runs over
    /// <paramref name="shown"/> (result time) of a result <paramref name="resultDurationMs"/> long: it comes and goes
    /// over <see cref="CARD_FADE_MS"/> where it meets the picture, and is there at once at the very start or end.
    /// </summary>
    public static double CardLevelAt(double resultMs, TimeRange shown, long resultDurationMs)
    {
        var length = CardFadeMs(shown);
        var level = 1d;
        if (shown.StartMs > 0)
        {
            level = Math.Min(level, (resultMs - shown.StartMs) / length);
        }

        if (shown.EndMs < resultDurationMs)
        {
            level = Math.Min(level, (shown.EndMs - resultMs) / length);
        }

        return Math.Clamp(level, 0, 1);
    }

    /// <summary>How long a card's background takes to come or go when shown over <paramref name="shown"/>: at most a quarter of it.</summary>
    public static long CardFadeMs(TimeRange shown) => Math.Max(1, Math.Min(CARD_FADE_MS, (shown.EndMs - shown.StartMs) / 4));

    /// <summary>Slow at both ends, quick in the middle: a close-up glides rather than jumps.</summary>
    public static double Ease(double amount) => amount * amount * (3 - (2 * amount));

    /// <summary>
    /// When a close-up runs in the result, and how long it eases in from the whole picture and out to it again; none
    /// (zero) at an end held across a cut.
    /// </summary>
    internal readonly record struct ZoomTimes(long StartMs, long EndMs, long EaseInMs, long EaseOutMs)
    {
        /// <summary>How long a moving close-up takes to glide: its whole time but the easing in and out.</summary>
        public long GlideMs => Math.Max(1, EndMs - StartMs - EaseInMs - EaseOutMs);

        /// <summary>How far in it is at <paramref name="resultMs"/> (inside its time), eased: 0 the whole picture, 1 all the way.</summary>
        public double AmountAt(double resultMs) =>
            Ease(Math.Clamp(Math.Min(Share(resultMs - StartMs, EaseInMs), Share(EndMs - resultMs, EaseOutMs)), 0, 1));

        private static double Share(double sinceEdge, long easeMs) => easeMs == 0 ? 1 : sinceEdge / easeMs;
    }

    private PictureLooks Copy(
        IReadOnlyList<HiddenArea>? hidden = null,
        IReadOnlyList<Caption>? captions = null,
        IReadOnlyList<PictureMark>? marks = null,
        IReadOnlyList<PictureZoom>? zooms = null,
        IReadOnlyList<FrameAim>? aims = null) =>
        new(hidden ?? Hidden, Crop, captions ?? Captions, FadeIn, FadeOut, marks ?? Marks, zooms ?? Zooms, FadeMs, aims ?? Aims);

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
