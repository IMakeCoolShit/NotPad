namespace NotPad.Services;

/// <summary>Remembers, for this session, which video and recording files failed to thumbnail.</summary>
/// <remarks>
/// A failed thumbnail writes no cache file, so without this every panel refresh would rerun ffmpeg to its
/// timeout. Failures are keyed by length and modification time, so a rewritten file is tried again.
/// Memory only: a new session retries once, which covers an ffmpeg installed in between.
/// </remarks>
internal sealed class ThumbnailFailureCache
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, (long Length, DateTime LastWriteUtc)> _failures = [];

    public bool ShouldSkip(Guid attachmentId, long length, DateTime lastWriteUtc)
    {
        lock (_gate)
        {
            return _failures.TryGetValue(attachmentId, out var failure) && failure.Length == length && failure.LastWriteUtc == lastWriteUtc;
        }
    }

    public void RecordFailure(Guid attachmentId, long length, DateTime lastWriteUtc)
    {
        lock (_gate)
        {
            _failures[attachmentId] = (length, lastWriteUtc);
        }
    }

    public void Forget(Guid attachmentId)
    {
        lock (_gate)
        {
            _failures.Remove(attachmentId);
        }
    }
}
