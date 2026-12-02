using Avalonia.Media.Imaging;
using NotPad.Core.Models;

namespace NotPad.Services;

/// <summary>Produces and caches the small preview shown on an attachment tile.</summary>
/// <remarks>
/// <para>
/// Two caches sit behind this: a PNG on disk under <c>thumbnails/</c>, which survives restarts
/// and is what makes reopening a note with forty screenshots instant, and a bounded in-memory
/// bitmap cache, which is what makes scrolling the panel free. Both are regenerable — deleting
/// the whole folder costs nothing but the next decode.
/// </para>
/// <para>
/// A null result is a normal outcome, not an error: the file may have been deleted outside the
/// application, a recording may have no frames, or its first frame may be corrupt. The tile
/// renders a placeholder and the row is left alone, because the user decides what happens to
/// their data.
/// </para>
/// </remarks>
internal interface IThumbnailService : IDisposable
{
    /// <summary>The tile bitmap, decoding it if needed. Call on the UI thread; decoding is not.</summary>
    public Task<Bitmap?> GetThumbnailAsync(Attachment attachment, CancellationToken cancellationToken = default);

    /// <summary>
    /// Renders and caches one thumbnail's PNG on a worker thread, without building a bitmap.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This exists so a panel full of screenshots can render its previews with bounded concurrency.
    /// <see cref="GetThumbnailAsync"/> cannot be used for that: it finishes by constructing an
    /// Avalonia <c>Bitmap</c>, which is only legal on the UI thread, and a
    /// <c>Parallel.ForEachAsync</c> body does not resume there.
    /// </para>
    /// <para>
    /// It returns nothing. The result is the file under <c>thumbnails/</c>, which the following
    /// <see cref="GetThumbnailAsync"/> call reads instead of rendering again.
    /// </para>
    /// </remarks>
    public Task PrepareThumbnailAsync(Attachment attachment, CancellationToken cancellationToken = default);

    /// <summary>Drops the cached bitmap for one attachment. Called after a rename or a delete.</summary>
    public void Invalidate(Guid attachmentId);
}
