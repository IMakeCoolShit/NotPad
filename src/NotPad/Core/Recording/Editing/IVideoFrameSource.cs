namespace NotPad.Core.Recording.Editing;

/// <summary>Pictures of a recording at a moment, for the editor's preview. Encoded bytes; the UI decodes them.</summary>
internal interface IVideoFrameSource : IDisposable
{
    public long DurationMs { get; }

    public int Width { get; }

    public int Height { get; }

    /// <summary>True when frames come fast enough to play (a .nxrec); false means step and scrub only (an MP4 grab).</summary>
    public bool CanPlay { get; }

    /// <summary>
    /// The source moment one step from <paramref name="fromMs"/> in <paramref name="direction"/> (+1 or -1): the next
    /// or previous frame for a .nxrec, a fixed grid for an MP4. Clamped to the recording.
    /// </summary>
    public long StepMs(long fromMs, int direction);

    /// <summary>Which picture <paramref name="positionMs"/> shows: two moments with the same key show the same one.</summary>
    /// <remarks>Lets playback skip fetching and decoding a picture already on screen, which a static recording is most of.</remarks>
    public long FrameKeyAt(long positionMs);

    /// <summary>The encoded image (JPEG/PNG) on screen at <paramref name="positionMs"/>.</summary>
    /// <exception cref="InvalidOperationException">No picture could be produced at that moment.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public Task<byte[]> GetFrameAsync(long positionMs, CancellationToken cancellationToken);
}
