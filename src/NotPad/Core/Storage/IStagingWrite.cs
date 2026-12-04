namespace NotPad.Core.Storage;

/// <summary>An in-progress attachment write that is not visible until it is committed.</summary>
/// <remarks>
/// Bytes are written into <c>tmp/</c>; only <see cref="CommitAsync"/> moves the finished file into place with a
/// same-volume rename, so a reader never sees a partial file. Disposing without committing aborts, and the row is
/// inserted only after the commit, so no row ever points at a missing file.
/// </remarks>
internal interface IStagingWrite : IAsyncDisposable
{
    /// <summary>The open, writable staging stream. The caller writes here and does not dispose it.</summary>
    public Stream Stream { get; }

    public string StagingPath { get; }

    /// <summary>The name the file will have under <c>attachments/</c> once committed.</summary>
    public string FinalFileName { get; }

    /// <summary>Flushes, closes, then atomically renames into <c>attachments/</c>. Returns the byte size.</summary>
    public Task<long> CommitAsync(CancellationToken cancellationToken = default);

    /// <summary>Closes and deletes the staging file. Called automatically by dispose if not committed.</summary>
    public void Abort();
}
