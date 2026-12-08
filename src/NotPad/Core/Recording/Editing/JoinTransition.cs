namespace NotPad.Core.Recording.Editing;

/// <summary>How the result passes from one kept part to the next at a join.</summary>
internal enum TransitionKind
{
    /// <summary>A plain cut.</summary>
    None,

    /// <summary>The one picture melts into the next.</summary>
    Crossfade,

    /// <summary>The picture goes to black, then comes up on the next.</summary>
    DipToBlack,

    /// <summary>The next picture slides in from the right, pushing the last one out.</summary>
    Slide,
}

/// <summary>
/// A transition into the kept range starting at <paramref name="AtMs"/> (source time) from the one before it. It
/// overlaps the two sides by <paramref name="LengthMs"/> of the result, so the result is that much shorter.
/// </summary>
internal readonly record struct JoinTransition(long AtMs, TransitionKind Kind, long LengthMs)
{
    /// <summary>The shortest transition: shorter reads as a glitch.</summary>
    public const long MIN_MS = 200;

    /// <summary>The longest transition.</summary>
    public const long MAX_MS = 3_000;

    /// <summary>The length a transition starts at.</summary>
    public const long DEFAULT_MS = 500;

    /// <summary>The name ffmpeg's <c>xfade</c> filter knows the kind by.</summary>
    public static string FfmpegName(TransitionKind kind) => kind switch
    {
        TransitionKind.DipToBlack => "fadeblack",
        TransitionKind.Slide => "slideleft",
        _ => "fade"
    };
}
