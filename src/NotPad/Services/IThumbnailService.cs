using Avalonia.Media.Imaging;
using NotPad.Core.Models;

namespace NotPad.Services;

/// <summary>Produces and caches the small preview shown on an attachment tile.</summary>
/// <remarks>
/// Backed by a PNG cache on disk under <c>thumbnails/</c> and a bounded in-memory bitmap cache; both are
/// regenerable. Null is a normal result (missing file, empty or corrupt recording): the tile shows a
/// placeholder and the row is left alone.
/// </remarks>
internal interface IThumbnailService : IDisposable
{
    /// <summary>The tile bitmap, decoding it if needed. Call on the UI thread; decoding is not.</summary>
    public Task<Bitmap?> GetThumbnailAsync(Attachment attachment, CancellationToken cancellationToken = default);

    /// <summary>
    /// Renders and caches one thumbnail's PNG on a worker thread, without building a bitmap.
    /// </summary>
    /// <remarks>
    /// Lets a panel render previews with bounded parallelism: <see cref="GetThumbnailAsync"/> builds an Avalonia
    /// <c>Bitmap</c>, which is only legal on the UI thread. The result is the PNG on disk, which the next
    /// <see cref="GetThumbnailAsync"/> call reads.
    /// </remarks>
    public Task PrepareThumbnailAsync(Attachment attachment, CancellationToken cancellationToken = default);

    /// <summary>Drops the cached bitmap for one attachment. Called after a rename or a delete.</summary>
    public void Invalidate(Guid attachmentId);
}
