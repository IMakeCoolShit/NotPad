namespace NotPad.Core.Storage;

/// <summary>The one implementation of <see cref="IStagingWrite"/>.</summary>
/// <remarks>
/// <para>
/// The ordering inside <see cref="CommitAsync"/> is the whole design: flush, close, measure,
/// rename, and only then mark the write committed. If the rename fails — the disk filled between
/// the last write and the move — the object is still uncommitted, so disposing it aborts and the
/// partial file is deleted. Marking it committed before the move would leave the partial file
/// behind in <c>tmp/</c> and report success for a file that never arrived.
/// </para>
/// </remarks>
internal sealed class StagingWrite(string stagingPath, string finalPath, string finalFileName, ILogSink log) : IStagingWrite
{
    private bool _committed;
    private bool _disposed;

    public Stream Stream { get; } = new FileStream(
        stagingPath,
        FileMode.CreateNew,
        FileAccess.Write,
        FileShare.None,
        AppConstants.FILE_STREAM_BUFFER_BYTES,
        FileOptions.Asynchronous | FileOptions.SequentialScan);

    public string StagingPath => stagingPath;

    public string FinalFileName => finalFileName;

    public async Task<long> CommitAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_committed)
        {
            throw new InvalidOperationException($"This staging write has already been committed: {finalFileName}");
        }

        await Stream.FlushAsync(cancellationToken);
        await Stream.DisposeAsync();

        var byteSize = new FileInfo(stagingPath).Length;
        File.Move(stagingPath, finalPath, overwrite: true);
        _committed = true;

        return byteSize;
    }

    public void Abort()
    {
        if (_committed)
        {
            return;
        }

        // Disposing an already-disposed FileStream is a no-op, which matters because a failed
        // CommitAsync gets here with the stream already closed.
        Stream.Dispose();

        try
        {
            File.Delete(stagingPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The file is still locked, most likely by an antivirus scanner that opened it the
            // moment it was closed. It is inside tmp/ and the next startup sweep will remove it,
            // so failing the abort here would turn a cosmetic leftover into a user-visible error.
            log.Warn($"StagingWrite - staging file left behind - Path={stagingPath} Error={ex.GetType().Name}");
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        Abort();

        return ValueTask.CompletedTask;
    }
}
