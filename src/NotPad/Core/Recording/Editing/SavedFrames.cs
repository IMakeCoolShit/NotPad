namespace NotPad.Core.Recording.Editing;

/// <summary>
/// The frames an MP4 save is made of: a steady number a second, each piece of the edit a whole number of them and its
/// sound exactly as long. Every cut, speed change, moved part and clip starts on a frame, so however many there are the
/// saved video is the edit's length to within a frame, and the sound never drifts from the picture.
/// </summary>
/// <remarks>
/// A piece starts on the frame nearest its place in the result (<see cref="Frames"/>). Each of its frames shows the
/// first source frame at or after that frame's moment in the source, as a grab at that moment does (<c>-ss</c> before
/// <c>-i</c>); the preview asks for the same moment (<see cref="ShownSourceMs"/>), so it shows the frame the save will.
/// </remarks>
internal static class SavedFrames
{
    /// <summary>The sample rate a save's sound is cut at, so each piece's sound is a whole number of samples.</summary>
    public const int SAMPLE_RATE = 48_000;

    private const double MILLISECONDS_PER_SECOND = 1_000;

    /// <summary>A source's own frame rate is kept up to this; a slower one is saved at <see cref="Mp4Cutter.ZOOM_FPS"/>.</summary>
    private const int MAX_KEPT_FPS = 60;

    /// <summary>How near a whole number a frame rate must be to be kept as that: 59.94 is sixty.</summary>
    private const double WHOLE_FPS_SLACK = 0.1;

    /// <summary>
    /// A moment this little before a frame's start counts as on it: a frame starting at 33⅓ ms is on screen at 33 ms, the
    /// millisecond the timeline rounds it to.
    /// </summary>
    private const double ON_FRAME_SLACK_MS = 0.5;

    /// <summary>The frame rate a save of a video made at <paramref name="sourceFps"/> is made at: its own when it is 30 to 60, else 30.</summary>
    public static int FpsFor(double? sourceFps)
    {
        if (sourceFps is not { } fps)
        {
            return Mp4Cutter.ZOOM_FPS;
        }

        var whole = Math.Round(fps);
        return whole > Mp4Cutter.ZOOM_FPS && whole <= MAX_KEPT_FPS && Math.Abs(fps - whole) <= WHOLE_FPS_SLACK ? (int)whole : Mp4Cutter.ZOOM_FPS;
    }

    /// <summary>The frame an edge of a piece at <paramref name="resultMs"/> falls on: the nearest.</summary>
    public static long EdgeFrame(double resultMs, int fps) => (long)Math.Round(resultMs * fps / MILLISECONDS_PER_SECOND, MidpointRounding.AwayFromZero);

    /// <summary>The frame on screen at <paramref name="resultMs"/> of the saved video.</summary>
    public static long FrameShownAt(double resultMs, int fps) => (long)Math.Floor((resultMs + ON_FRAME_SLACK_MS) * fps / MILLISECONDS_PER_SECOND);

    /// <summary>Where frame <paramref name="frame"/> starts in the saved sound, in samples.</summary>
    public static long SampleAt(long frame, int fps) => (long)Math.Round((double)frame * SAMPLE_RATE / fps, MidpointRounding.AwayFromZero);

    /// <summary>The saved frames <paramref name="piece"/> fills: the first, and how many (none for a piece shorter than half a frame).</summary>
    public static (long First, long Count) Frames(KeptPiece piece, int fps)
    {
        var first = EdgeFrame(piece.ResultStartMs, fps);
        return (first, Math.Max(0, EdgeFrame(piece.ResultEndMs, fps) - first));
    }

    /// <summary>How many samples of sound <paramref name="piece"/> fills: exactly its frames' length.</summary>
    public static long Samples(KeptPiece piece, int fps)
    {
        var (first, count) = Frames(piece, fps);
        return SampleAt(first + count, fps) - SampleAt(first, fps);
    }

    /// <summary>How many frames the saved video has.</summary>
    public static long FrameCount(EditDecisionList edits, int fps) => edits.Pieces.Count == 0 ? 0 : EdgeFrame(edits.Pieces[^1].ResultEndMs, fps);

    /// <summary>
    /// The source moment saved frame <paramref name="frame"/> shows (the first source frame at or after it): its piece's
    /// start, and its frames from there at the piece's speed. Clamped to the saved frames.
    /// </summary>
    public static double SourceMsOfFrame(EditDecisionList edits, long frame, int fps)
    {
        var wanted = Math.Clamp(frame, 0, Math.Max(0, FrameCount(edits, fps) - 1));
        foreach (var piece in edits.Pieces)
        {
            var (first, count) = Frames(piece, fps);
            if (count > 0 && wanted < first + count)
            {
                return piece.Source.StartMs + (Math.Max(0, wanted - first) * MILLISECONDS_PER_SECOND / fps * piece.Factor);
            }
        }

        // The pieces fill the saved frames end to end, so only an edit with nothing kept gets here.
        return edits.Pieces.Count == 0 ? 0 : edits.Pieces[^1].Source.StartMs;
    }

    /// <summary>
    /// The source moment whose picture the saved video shows where the source is at <paramref name="sourceMs"/>, or null
    /// when that moment is cut.
    /// </summary>
    public static double? ShownSourceMs(EditDecisionList edits, double sourceMs, int fps)
    {
        foreach (var piece in edits.Pieces)
        {
            if (sourceMs >= piece.Source.StartMs && sourceMs < piece.Source.EndMs)
            {
                var resultMs = piece.ResultStartMs + ((sourceMs - piece.Source.StartMs) / piece.Factor);
                return SourceMsOfFrame(edits, FrameShownAt(resultMs, fps), fps);
            }
        }

        return null;
    }
}
