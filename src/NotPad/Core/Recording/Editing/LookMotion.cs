using System.Globalization;

namespace NotPad.Core.Recording.Editing;

/// <summary>How words or a drawing come on and go off the picture.</summary>
internal enum LookAnimation
{
    /// <summary>On and off at once.</summary>
    None,

    /// <summary>Fades in and out.</summary>
    Fade,

    /// <summary>Rises a little into place while fading in, and sinks away while fading out.</summary>
    SlideUp,

    /// <summary>Grows into place from smaller, and shrinks away.</summary>
    Pop,
}

/// <summary>An animation and how long each end of it takes, in the result.</summary>
internal readonly record struct LookMotion(LookAnimation Kind, long LengthMs)
{
    /// <summary>The shortest animation.</summary>
    public const long MIN_MS = 100;

    /// <summary>The longest animation.</summary>
    public const long MAX_MS = 2_000;

    /// <summary>The length an animation starts at.</summary>
    public const long DEFAULT_MS = 400;

    /// <summary>How far a slide rises, as a fraction of the picture's height.</summary>
    public const double RISE = 0.06;

    /// <summary>How small a pop starts, against its full size.</summary>
    public const double POP_FROM = 0.6;

    /// <summary>On and off at once.</summary>
    public static LookMotion None { get; } = new(LookAnimation.None, 0);

    public bool IsNone => Kind == LookAnimation.None || LengthMs <= 0;

    /// <summary>How long each end takes when shown for <paramref name="shownMs"/>: at most half of it.</summary>
    public double EndLengthMs(long shownMs) => Math.Max(1, Math.Min(Math.Clamp(LengthMs, MIN_MS, MAX_MS), shownMs / 2d));

    /// <summary>
    /// How it looks at <paramref name="resultMs"/> when shown over [startMs, endMs) of the result: fully there in the
    /// middle, coming on and going off at the ends.
    /// </summary>
    public LookPose PoseAt(double resultMs, long startMs, long endMs)
    {
        if (IsNone)
        {
            return LookPose.Still;
        }

        var length = EndLengthMs(endMs - startMs);
        var amount = Math.Clamp(Math.Min(resultMs - startMs, endMs - resultMs) / length, 0, 1);
        return Kind switch
        {
            LookAnimation.Fade => new LookPose(amount, 0, 1),
            LookAnimation.SlideUp => new LookPose(amount, RISE * (1 - amount), 1),
            _ => new LookPose(Math.Min(1, amount * 2), 0, POP_FROM + ((1 - POP_FROM) * amount))
        };
    }

    /// <summary>
    /// The ffmpeg expression for how far on it is at <c>t</c>, 0 to 1, over [startMs, endMs) of the result: what
    /// <see cref="PoseAt"/> works out, for a save.
    /// </summary>
    public string AmountExpression(long startMs, long endMs)
    {
        var length = EndLengthMs(endMs - startMs) / 1_000;
        var start = FfmpegProcess.Seconds(startMs);
        var end = FfmpegProcess.Seconds(endMs);
        return string.Create(CultureInfo.InvariantCulture, $"clip(min((t-{start})/{length:0.###},({end}-t)/{length:0.###}),0,1)");
    }

    /// <summary>The middle of a caption on the picture, as fractions of it: what a pop grows from.</summary>
    public static (double X, double Y) CentreOf(CaptionPlacement placement) => placement switch
    {
        CaptionPlacement.Top => (0.5, 0.1),
        CaptionPlacement.Middle => (0.5, 0.5),
        _ => (0.5, 0.88)
    };
}

/// <summary>How a caption or drawing shows at one moment of its animation.</summary>
/// <param name="Alpha">How solid: 1 in full, 0 not there.</param>
/// <param name="Rise">How far below its place it is, as a fraction of the picture's height.</param>
/// <param name="Scale">How big against its full size.</param>
internal readonly record struct LookPose(double Alpha, double Rise, double Scale)
{
    /// <summary>In place, in full.</summary>
    public static LookPose Still { get; } = new(1, 0, 1);

    public bool IsStill => Alpha >= 1 && Rise <= 0 && Scale >= 1;
}

/// <summary>Works out how the animated captions and marks show at a moment of the result.</summary>
internal static class LookPoses
{
    /// <summary>
    /// The pose of each animated caption or mark at <paramref name="resultMs"/>, by id; null when none is animated or
    /// the moment is not in the result, so everything is drawn still.
    /// </summary>
    public static Func<Guid, LookPose>? For(EditDecisionList edits, long? resultMs)
    {
        if (resultMs is not { } at)
        {
            return null;
        }

        Dictionary<Guid, LookPose> poses = [];
        foreach (var (id, shown, motion) in edits.Looks.Captions.Select(caption => (caption.Id, caption.Shown, caption.Motion))
            .Concat(edits.Looks.Marks.Select(mark => (mark.Id, mark.Shown, mark.Motion))))
        {
            if (motion.IsNone || ShownInResult(edits, shown) is not { } range || at < range.StartMs || at >= range.EndMs)
            {
                continue;
            }

            poses[id] = motion.PoseAt(at, range.StartMs, range.EndMs);
        }

        return poses.Count == 0 ? null : id => poses.TryGetValue(id, out var pose) ? pose : LookPose.Still;
    }

    /// <summary>
    /// How much of each card's background shows at <paramref name="resultMs"/>, by id
    /// (<see cref="PictureLooks.CardLevelAt"/>); null when no card comes or goes then, so each shows in full.
    /// </summary>
    public static Func<Guid, double>? CardLevels(EditDecisionList edits, long? resultMs)
    {
        if (resultMs is not { } at)
        {
            return null;
        }

        Dictionary<Guid, double> levels = [];
        foreach (var card in edits.Looks.Captions.Where(caption => caption.IsCard))
        {
            if (ShownInResult(edits, card.Shown) is { } range && at >= range.StartMs && at < range.EndMs)
            {
                var level = PictureLooks.CardLevelAt(at, range, edits.ResultDurationMs);
                if (level < 1)
                {
                    levels[card.Id] = level;
                }
            }
        }

        return levels.Count == 0 ? null : id => levels.TryGetValue(id, out var level) ? level : 1;
    }

    /// <summary>When <paramref name="shown"/> (source time) runs in the result, first kept moment to last; null when all of it is cut.</summary>
    public static TimeRange? ShownInResult(EditDecisionList edits, TimeRange shown)
    {
        var inResult = edits.InResult(shown);
        return inResult.Count == 0 ? null : new TimeRange(inResult[0].StartMs, inResult[^1].EndMs);
    }
}
