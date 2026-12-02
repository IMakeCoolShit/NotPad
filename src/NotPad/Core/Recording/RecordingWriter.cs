using System.Buffers.Binary;
using System.Globalization;

namespace NotPad.Core.Recording;

/// <summary>Append-only writer for the <c>.nxrec</c> container.</summary>
/// <remarks>
/// <para>
/// <b>It never seeks backwards while recording, and that is the entire design.</b> A ZIP of
/// JPEGs would have been simpler and is unusable here: a ZIP writes its central directory at the
/// end, so a process killed mid-recording produces a file with no directory and therefore no
/// recoverable frames at all. This app exists for bug hunting, and the application crashing is
/// frequently the bug being recorded — losing the recording at exactly that moment would be
/// perverse.
/// </para>
/// <para>
/// The one backward seek is in <see cref="Complete"/>, which rewrites the two flag bytes at
/// offset 22 <i>after</i> the trailer is on disk. If the process dies before that, the file
/// simply reads as non-finalized, which is a correct description of what happened.
/// </para>
/// </remarks>
internal sealed class RecordingWriter : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly byte[] _frameHeaderBuffer = new byte[RecordingFormat.FRAME_HEADER_LENGTH];

    private int _framesSinceFlush;
    private bool _completed;
    private bool _disposed;

    private RecordingWriter(Stream stream, bool leaveOpen)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
    }

    public int FrameCount { get; private set; }

    public long BytesWritten { get; private set; }

    /// <summary>True once <see cref="Complete"/> has written the trailer.</summary>
    public bool IsCompleted => _completed;

    /// <summary>Writes and flushes the 32-byte header immediately, so the file identifies itself from byte zero.</summary>
    internal static RecordingWriter Create(
        Stream stream,
        int width,
        int height,
        RecordingCodec codec,
        DateTime startedUtc,
        bool leaveOpen = false)
    {
        if (!stream.CanWrite)
        {
            throw new ArgumentException("A recording must be written to a writable stream.", nameof(stream));
        }

        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException(
                $"Recording dimensions must be positive but were {width.ToString(CultureInfo.InvariantCulture)}x{height.ToString(CultureInfo.InvariantCulture)}.",
                nameof(width));
        }

        RecordingWriter writer = new(stream, leaveOpen);

        Span<byte> headerBytes = stackalloc byte[RecordingFormat.HEADER_LENGTH];
        RecordingHeader.Create(width, height, codec, startedUtc).WriteTo(headerBytes);

        stream.Write(headerBytes);
        stream.Flush();
        writer.BytesWritten = RecordingFormat.HEADER_LENGTH;

        return writer;
    }

    /// <summary>Appends one encoded frame.</summary>
    /// <remarks>
    /// Timestamps must be non-decreasing, but need not be evenly spaced: duplicate frames are
    /// elided by the recorder, so gaps are normal and the player is timestamp-driven for exactly
    /// that reason.
    /// </remarks>
    public void WriteFrame(int timestampMs, ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_completed)
        {
            throw new InvalidOperationException("Frames cannot be appended after the recording has been completed.");
        }

        if (payload.Length <= 0 || payload.Length > RecordingFormat.MAX_FRAME_PAYLOAD_BYTES)
        {
            throw new ArgumentException(
                $"Frame payload must be between 1 and {RecordingFormat.MAX_FRAME_PAYLOAD_BYTES.ToString(CultureInfo.InvariantCulture)} bytes "
                + $"but was {payload.Length.ToString(CultureInfo.InvariantCulture)}.",
                nameof(payload));
        }

        var header = _frameHeaderBuffer.AsSpan();
        RecordingFormat.FrameMagic.CopyTo(header);
        BinaryPrimitives.WriteInt32LittleEndian(
            header.Slice(RecordingFormat.FRAME_TIMESTAMP_OFFSET, RecordingFormat.FRAME_FIELD_LENGTH), timestampMs);
        BinaryPrimitives.WriteInt32LittleEndian(
            header.Slice(RecordingFormat.FRAME_LENGTH_OFFSET, RecordingFormat.FRAME_FIELD_LENGTH), payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(
            header.Slice(RecordingFormat.FRAME_CRC_OFFSET, RecordingFormat.FRAME_FIELD_LENGTH), Crc32.Compute(payload));

        _stream.Write(header);
        _stream.Write(payload);

        FrameCount++;
        BytesWritten += RecordingFormat.FRAME_HEADER_LENGTH + payload.Length;

        if (++_framesSinceFlush >= RecordingFormat.FLUSH_EVERY_FRAMES)
        {
            _framesSinceFlush = 0;
            _stream.Flush();
        }
    }

    /// <summary>Appends the trailer and sets the finalized flag. Call once, then dispose.</summary>
    /// <param name="durationMs">Wall-clock elapsed time at stop, not the last frame timestamp.</param>
    public void Complete(int durationMs)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_completed)
        {
            return;
        }

        Span<byte> trailerBytes = stackalloc byte[RecordingFormat.TRAILER_LENGTH];
        RecordingTrailer.Create(FrameCount, durationMs).WriteTo(trailerBytes);

        _stream.Write(trailerBytes);
        _stream.Flush();

        BytesWritten += RecordingFormat.TRAILER_LENGTH;
        _completed = true;

        MarkHeaderFinalized();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // An incomplete recording is flushed but deliberately not completed: the missing trailer
        // is how a reader knows it was cut short, and inventing one here would claim a duration
        // and a frame count that nothing verified.
        _stream.Flush();

        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }

    /// <summary>
    /// Rewrites the two flag bytes at offset 22, after the trailer is already on disk. Skipped on
    /// a non-seekable stream, which costs nothing: the reader decides <c>IsFinalized</c> from the
    /// trailer's own CRC, and treats the flag as corroboration rather than as the source of truth.
    /// </summary>
    private void MarkHeaderFinalized()
    {
        if (!_stream.CanSeek)
        {
            return;
        }

        var endPosition = _stream.Position;

        Span<byte> flagBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16LittleEndian(flagBytes, RecordingFormat.FLAG_FINALIZED);

        _stream.Position = RecordingFormat.HEADER_FLAGS_OFFSET;
        _stream.Write(flagBytes);
        _stream.Flush();
        _stream.Position = endPosition;
    }
}
