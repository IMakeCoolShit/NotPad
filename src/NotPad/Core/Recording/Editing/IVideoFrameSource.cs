using System.Runtime.CompilerServices;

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
    /// <exception cref="RecordingEditException">No picture could be produced at that moment.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public Task<byte[]> GetFrameAsync(long positionMs, CancellationToken cancellationToken);

    /// <summary>
    /// The frames a second a save of this video is made at, each showing the first frame at or after its moment
    /// (<see cref="SavedFrames"/>); null when a save keeps the video's own frames and times, as a .nxrec's does.
    /// </summary>
    public int? SavedFps => null;

    /// <summary>The encoded image at <paramref name="positionMs"/>, a moment to a fraction of a millisecond.</summary>
    /// <exception cref="RecordingEditException">No picture could be produced at that moment.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public Task<byte[]> GetFrameAtAsync(double positionMs, CancellationToken cancellationToken) =>
        GetFrameAsync((long)Math.Floor(positionMs), cancellationToken);

    /// <summary>
    /// The picture at <paramref name="positionMs"/> at its best, for keeping as an image: full size, and lossless where
    /// the source allows (an MP4 is grabbed as a PNG). By default the preview's own picture.
    /// </summary>
    /// <exception cref="RecordingEditException">No picture could be produced at that moment.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public Task<byte[]> GetStillAsync(long positionMs, CancellationToken cancellationToken) =>
        GetFrameAsync(positionMs, cancellationToken);

    /// <summary>
    /// A small picture of <paramref name="positionMs"/> for the editor's filmstrip, about <paramref name="maxHeight"/>
    /// pixels tall or larger; the caller scales it to fit. Need not be frame-exact.
    /// </summary>
    /// <remarks>By default the full picture, which a .nxrec reads as cheaply as any; an MP4 grabs a small one.</remarks>
    /// <exception cref="RecordingEditException">No picture could be produced at that moment.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public Task<byte[]> GetThumbnailAsync(long positionMs, int maxHeight, CancellationToken cancellationToken) =>
        GetFrameAsync(positionMs, cancellationToken);

    /// <summary>
    /// The filmstrip's pictures of <paramref name="count"/> moments: <paramref name="firstMs"/> and every
    /// <paramref name="stepMs"/> after it, in order, each handed over as soon as it is ready. May end early when the
    /// rest cannot be read that way; the caller asks for those one at a time.
    /// </summary>
    /// <remarks>By default one <see cref="GetThumbnailAsync"/> after another; an MP4 reads them all in one pass.</remarks>
    /// <exception cref="RecordingEditException">The next moment's picture could not be produced.</exception>
    /// <exception cref="OperationCanceledException">Cancelled.</exception>
    public async IAsyncEnumerable<byte[]> GetThumbnailsAsync(
        long firstMs, long stepMs, int count, int maxHeight, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        for (var index = 0; index < count; index++)
        {
            yield return await GetThumbnailAsync(firstMs + (index * stepMs), maxHeight, cancellationToken).ConfigureAwait(false);
        }
    }
}
