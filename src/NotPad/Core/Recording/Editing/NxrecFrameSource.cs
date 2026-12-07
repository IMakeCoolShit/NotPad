namespace NotPad.Core.Recording.Editing;

/// <summary>Serves a .nxrec's own frames, which are already encoded images, so playing needs no decode here.</summary>
/// <remarks>
/// The reader seeks a single stream, so two overlapping reads would interleave their positions; reads are serialised
/// and run off the caller's thread because a frame can be a few megabytes of PNG.
/// </remarks>
internal sealed class NxrecFrameSource(RecordingReader reader) : IVideoFrameSource
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    public long DurationMs => reader.DurationMs;

    public int Width => reader.Width;

    public int Height => reader.Height;

    public bool CanPlay => true;

    public long StepMs(long fromMs, int direction)
    {
        if (reader.FrameCount == 0)
        {
            return 0;
        }

        var clamped = Math.Clamp(fromMs, 0, DurationMs);
        var index = IndexAt(clamped);
        if (direction > 0)
        {
            return index + 1 < reader.FrameCount ? reader.Frames[index + 1].TimestampMs : clamped;
        }

        // Back from mid-frame lands on that frame's own start; from its start, on the frame before.
        var current = reader.Frames[index].TimestampMs;
        if (current < clamped)
        {
            return current;
        }

        return index > 0 ? reader.Frames[index - 1].TimestampMs : 0;
    }

    public long FrameKeyAt(long positionMs) => reader.FrameCount == 0 ? 0 : IndexAt(positionMs);

    public async Task<byte[]> GetFrameAsync(long positionMs, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (reader.FrameCount == 0)
        {
            throw new RecordingEditException(RecordingEditService.NO_FRAMES_MESSAGE);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var index = IndexAt(positionMs);
            return await Task.Run(() => reader.ReadFramePayload(index), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The frame on screen at <paramref name="positionMs"/>: the last one starting at or before it.</summary>
    private int IndexAt(long positionMs) => reader.FindFrameIndexAt((int)Math.Clamp(positionMs, 0, int.MaxValue));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        reader.Dispose();
        _gate.Dispose();
    }
}
