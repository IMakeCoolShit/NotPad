namespace NotPad.Core.Recording;

/// <summary>What finalizing a fragmented recording produced, best first.</summary>
internal enum Mp4FinalizeOutcome
{
    /// <summary>A progressive MP4 with the index up front: seekable, with a length, everywhere.</summary>
    Progressive = 0,

    /// <summary>Progressive, but the audio stream could not be remuxed and was left out.</summary>
    ProgressiveVideoOnly = 1,

    /// <summary>The remux failed; the fragmented original still plays, without a length in some players.</summary>
    FragmentedAsIs = 2,

    /// <summary>Not a playable MP4 at all, such as a header that was never written. Discard it.</summary>
    Unreadable = 3
}
