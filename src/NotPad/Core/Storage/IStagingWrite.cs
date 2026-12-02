namespace NotPad.Core.Storage;

/// <summary>An in-progress attachment write that is not visible until it is committed.</summary>
/// <remarks>
/// <para>
/// <b>This is what makes a crash mid-recording leave no garbage behind.</b> Bytes are written
/// into <c>tmp/</c>, not into <c>attachments/</c>. Only <see cref="CommitAsync"/> moves the
/// finished file into place, and because <c>tmp/</c> lives inside the data folder that move is a
/// same-volume rename — instantaneous and atomic. A reader therefore never sees a partial file:
/// it either is not there or it is complete.
/// </para>
/// <para>
/// Disposing without committing aborts. That is the default on every exception path, so a
/// failed encode, a full disk or a killed process all leave the partial file in <c>tmp/</c>,
/// where the startup sweep removes it. The database row is only inserted after the commit
/// returns, so there is no window in which a row points at a file that does not exist.
/// </para>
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
