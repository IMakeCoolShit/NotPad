namespace NotPad.Services;

/// <summary>Remembers, for this session, which video and recording files failed to thumbnail.</summary>
/// <remarks>
/// <para>
/// A failed thumbnail writes no cache file, so every panel refresh tried again: for a broken MP4
/// that was one ffmpeg process per refresh per tile, each running to its timeout, for as long as
/// the note was open. A failure is now remembered against the file's length and modification
/// time, so a file that is re-written (a recording replaced, a link pointing at a new file) is
/// tried again, and an unchanged broken one is not.
/// </para>
/// <para>
/// Memory only: a new session gets one fresh attempt, which is cheap and covers an ffmpeg that
/// was installed or upgraded in between.
/// </para>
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
