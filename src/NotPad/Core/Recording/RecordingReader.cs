using System.Buffers.Binary;
using System.Globalization;
using Microsoft.Win32.SafeHandles;

namespace NotPad.Core.Recording;

/// <summary>Reads an <c>.nxrec</c>, tolerating a file that was cut short by a crash.</summary>
/// <remarks>
/// <para>
/// <b>Only a bad header is fatal.</b> A truncated tail, a frame magic that does not match, an
/// absurd payload length — all of those stop the scan and set <see cref="IsTruncated"/>, and
/// every frame indexed before that point remains playable. That is the property the whole
/// container format exists to provide, and it is why the file this reader opens after a crash
/// is still worth opening.
/// </para>
/// <para>
/// <b>CRCs are verified lazily, in <see cref="ReadFramePayload"/>, never during the scan.</b>
/// Opening a 400 MB recording must not read 400 MB. The consequence is that a frame whose length
/// field survived corruption but whose payload did not is only detected when it is displayed —
/// which is fine, because the player catches that per frame, logs it, and holds the previous
/// frame rather than stopping.
/// </para>
/// <para>
/// <b>Every length is checked against both the format ceiling and the remaining file length
/// before anything is allocated.</b> A crafted file cannot make this class ask for an arbitrary
/// amount of memory.
/// </para>
/// </remarks>
internal sealed class RecordingReader : IDisposable
{
    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly List<RecordingFrameInfo> _frames;

    private bool _disposed;

    private RecordingReader(Stream stream, bool leaveOpen, RecordingHeader header, List<RecordingFrameInfo> frames)
    {
        _stream = stream;
        _leaveOpen = leaveOpen;
        _frames = frames;

        Width = header.Width;
        Height = header.Height;
        Codec = header.Codec;
        StartedUtc = header.StartedUtc;
    }

    public int Width { get; }

    public int Height { get; }

    public RecordingCodec Codec { get; }

    public DateTime StartedUtc { get; }

    public int FrameCount => _frames.Count;

    /// <summary>Wall-clock length. Taken from the trailer when finalized, estimated otherwise.</summary>
    public int DurationMs { get; private set; }

    /// <summary>True when a valid, CRC-checked trailer was found.</summary>
    public bool IsFinalized { get; private set; }

    /// <summary>True when the scan stopped early. Every frame before that point is still readable.</summary>
    public bool IsTruncated { get; private set; }

    public IReadOnlyList<RecordingFrameInfo> Frames => _frames;

    /// <summary>Validates the header, reads the trailer if present, then indexes every intact frame.</summary>
    /// <exception cref="RecordingFormatException">The header is missing, not an <c>.nxrec</c>, or a future major version.</exception>
    internal static RecordingReader Open(Stream stream, bool leaveOpen = false)
    {
        if (!stream.CanRead || !stream.CanSeek)
        {
            throw new ArgumentException("A recording must be read from a readable, seekable stream.", nameof(stream));
        }

        var header = ReadAndValidateHeader(stream);

        RecordingReader reader = new(stream, leaveOpen, header, []);
        reader.BuildIndex(header);

        return reader;
    }

    internal static RecordingReader OpenFile(string path)
    {
        var stream = OpenSequential(path);

        try
        {
            return Open(stream, leaveOpen: false);
        }
        catch
        {
            // Open owns the stream only once it has succeeded. A header that fails validation must
            // not leave the file handle open.
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Reads what an attachment row needs — dimensions, duration and frame count — without
    /// building the frame index.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every field it returns lives in the 32-byte header or the 24-byte trailer, so a finalized
    /// recording of any size costs two reads. Importing a 363 MB recording previously opened a
    /// full reader for three integers, and rendering its thumbnail did the same for frame zero.
    /// </para>
    /// <para>
    /// A recording with no valid trailer — one the process was killed during — falls back to the
    /// full reader, because its duration can only be estimated from the last indexed frame. That
    /// is the rare case, and paying for it there rather than always is the point.
    /// </para>
    /// </remarks>
    /// <exception cref="RecordingFormatException">The header is missing, wrong, or a future major version.</exception>
    internal static RecordingMetadata ReadMetadata(string path)
    {
        using var stream = OpenSequential(path);

        var header = ReadAndValidateHeader(stream);

        Span<byte> trailerBytes = stackalloc byte[RecordingFormat.TRAILER_LENGTH];
        var fileLength = stream.Length;

        if (fileLength >= RecordingFormat.HEADER_LENGTH + RecordingFormat.TRAILER_LENGTH)
        {
            stream.Position = fileLength - RecordingFormat.TRAILER_LENGTH;
            stream.ReadExactly(trailerBytes);

            if (RecordingTrailer.TryRead(trailerBytes, out var trailer))
            {
                return new RecordingMetadata(
                    header.Width,
                    header.Height,
                    Math.Max(0, trailer.DurationMs),
                    Math.Max(0, trailer.FrameCount),
                    IsFinalized: true);
            }
        }

        using var reader = OpenFile(path);

        return new RecordingMetadata(
            reader.Width,
            reader.Height,
            Math.Max(0, reader.DurationMs),
            reader.FrameCount,
            reader.IsFinalized);
    }

    /// <summary>
    /// Reads the first frame's payload — the thumbnail frame — without indexing the rest.
    /// </summary>
    /// <remarks>
    /// Null when the recording holds no readable frame. The CRC is verified, as it is on every
    /// other payload read, because a thumbnail rendered from corrupt bytes is a broken tile the
    /// user has no way to explain.
    /// </remarks>
    /// <exception cref="RecordingFormatException">The header is wrong, or the frame failed its checksum.</exception>
    internal static byte[]? ReadFirstFramePayload(string path)
    {
        using var stream = OpenSequential(path);

        ReadAndValidateHeader(stream);

        if (stream.Length < RecordingFormat.HEADER_LENGTH + RecordingFormat.FRAME_HEADER_LENGTH)
        {
            return null;
        }

        Span<byte> frameHeader = stackalloc byte[RecordingFormat.FRAME_HEADER_LENGTH];
        stream.Position = RecordingFormat.HEADER_LENGTH;
        stream.ReadExactly(frameHeader);

        if (!frameHeader.Slice(0, RecordingFormat.FRAME_MAGIC_LENGTH).SequenceEqual(RecordingFormat.FrameMagic))
        {
            return null;
        }

        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(
            frameHeader.Slice(RecordingFormat.FRAME_LENGTH_OFFSET, RecordingFormat.FRAME_FIELD_LENGTH));
        var expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(
            frameHeader.Slice(RecordingFormat.FRAME_CRC_OFFSET, RecordingFormat.FRAME_FIELD_LENGTH));

        var payloadOffset = (long)RecordingFormat.HEADER_LENGTH + RecordingFormat.FRAME_HEADER_LENGTH;

        // The same two checks the scan makes, in the same order and before any allocation.
        if (payloadLength <= 0
            || payloadLength > RecordingFormat.MAX_FRAME_PAYLOAD_BYTES
            || payloadOffset + payloadLength > stream.Length)
        {
            return null;
        }

        var payload = new byte[payloadLength];
        stream.Position = payloadOffset;
        stream.ReadExactly(payload);

        var actualCrc = Crc32.Compute(payload);
        if (actualCrc != expectedCrc)
        {
            throw new RecordingFormatException(
                $"Frame 0 failed its checksum (expected {expectedCrc.ToString("X8", CultureInfo.InvariantCulture)}, "
                + $"got {actualCrc.ToString("X8", CultureInfo.InvariantCulture)})",
                payloadOffset);
        }

        return payload;
    }

    /// <summary>Reads one frame payload and verifies its CRC.</summary>
    /// <exception cref="RecordingFormatException">The stored CRC does not match the bytes read.</exception>
    public byte[] ReadFramePayload(int index)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (index < 0 || index >= _frames.Count)
        {
            throw new ArgumentOutOfRangeException(
                nameof(index),
                index,
                $"This recording has {_frames.Count.ToString(CultureInfo.InvariantCulture)} frames.");
        }

        var frame = _frames[index];
        var payload = new byte[frame.PayloadLength];

        _stream.Position = frame.PayloadOffset;
        _stream.ReadExactly(payload);

        var actualCrc = Crc32.Compute(payload);
        if (actualCrc != frame.Crc32)
        {
            throw new RecordingFormatException(
                $"Frame {index.ToString(CultureInfo.InvariantCulture)} failed its checksum "
                + $"(expected {frame.Crc32.ToString("X8", CultureInfo.InvariantCulture)}, "
                + $"got {actualCrc.ToString("X8", CultureInfo.InvariantCulture)})",
                frame.PayloadOffset);
        }

        return payload;
    }

    /// <summary>
    /// Index of the frame that should be on screen at <paramref name="elapsedMs"/>: the greatest
    /// timestamp less than or equal to it, or 0 when the time precedes the first frame.
    /// </summary>
    /// <remarks>
    /// A binary search rather than a scan, because the player calls this on every 16 ms tick and
    /// a recording can hold thousands of frames. Timestamps are non-uniform — duplicate frames
    /// are never written — which is exactly why playback is driven by time rather than by frame
    /// number.
    /// </remarks>
    public int FindFrameIndexAt(int elapsedMs)
    {
        if (_frames.Count == 0)
        {
            return 0;
        }

        var low = 0;
        var high = _frames.Count - 1;
        var result = 0;

        while (low <= high)
        {
            var middle = low + ((high - low) / 2);

            if (_frames[middle].TimestampMs <= elapsedMs)
            {
                result = middle;
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return result;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (!_leaveOpen)
        {
            _stream.Dispose();
        }
    }

    private static FileStream OpenSequential(string path) => new(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.Read,
        AppConstants.FILE_STREAM_BUFFER_BYTES,
        FileOptions.RandomAccess);

    private static RecordingHeader ReadAndValidateHeader(Stream stream)
    {
        if (stream.Length < RecordingFormat.HEADER_LENGTH)
        {
            throw new RecordingFormatException(
                $"A recording needs at least {RecordingFormat.HEADER_LENGTH.ToString(CultureInfo.InvariantCulture)} bytes "
                + $"but this file has {stream.Length.ToString(CultureInfo.InvariantCulture)}",
                0);
        }

        Span<byte> headerBytes = stackalloc byte[RecordingFormat.HEADER_LENGTH];
        stream.Position = 0;
        stream.ReadExactly(headerBytes);

        if (!RecordingHeader.TryRead(headerBytes, out var header))
        {
            throw new RecordingFormatException("This file is not a NotPad recording", 0);
        }

        if (header.VersionMajor != RecordingFormat.VERSION_MAJOR)
        {
            throw new RecordingFormatException(
                $"This recording is format version {header.VersionMajor.ToString(CultureInfo.InvariantCulture)} and this build "
                + $"understands version {RecordingFormat.VERSION_MAJOR.ToString(CultureInfo.InvariantCulture)}",
                RecordingFormat.HEADER_LENGTH);
        }

        if (header.Width <= 0 || header.Height <= 0)
        {
            throw new RecordingFormatException(
                $"This recording declares impossible dimensions: {header.Width.ToString(CultureInfo.InvariantCulture)}"
                + $"x{header.Height.ToString(CultureInfo.InvariantCulture)}",
                0);
        }

        return header;
    }

    private void BuildIndex(RecordingHeader header)
    {
        var fileLength = _stream.Length;
        var scanLimit = fileLength;

        if (TryReadTrailer(fileLength, out var trailer))
        {
            IsFinalized = true;
            DurationMs = trailer.DurationMs;
            scanLimit = fileLength - RecordingFormat.TRAILER_LENGTH;
        }

        ScanFrames(scanLimit);

        if (IsFinalized)
        {
            // The scan is the authority. A trailer claiming more frames than the file actually
            // holds means the tail was lost after the trailer was written, or the file was edited.
            if (_frames.Count < trailer.FrameCount)
            {
                IsTruncated = true;
            }
        }
        else
        {
            DurationMs = EstimateDuration();
        }

        // A header flag that disagrees with the trailer is not trusted: the trailer carries a CRC
        // and the flag does not.
        if (header.IsFinalized && !IsFinalized)
        {
            IsTruncated = true;
        }
    }

    private bool TryReadTrailer(long fileLength, out RecordingTrailer trailer)
    {
        trailer = default;

        if (fileLength < RecordingFormat.HEADER_LENGTH + RecordingFormat.TRAILER_LENGTH)
        {
            return false;
        }

        Span<byte> trailerBytes = stackalloc byte[RecordingFormat.TRAILER_LENGTH];
        _stream.Position = fileLength - RecordingFormat.TRAILER_LENGTH;
        _stream.ReadExactly(trailerBytes);

        return RecordingTrailer.TryRead(trailerBytes, out trailer);
    }

    /// <summary>Indexes every intact frame record between the header and <paramref name="scanLimit"/>.</summary>
    /// <remarks>
    /// <para>
    /// <b>The scan reads through the file handle, not the stream, when it can.</b> A frame payload
    /// is typically larger than the stream's buffer, so seeking to the next 16-byte header lands
    /// outside the buffered range and the <c>FileStream</c> discards its buffer and issues a fresh
    /// 64 KB physical read to satisfy a 16-byte request. Indexing a 363 MB recording that way
    /// reads 192 MB of it, which is exactly what this class's doc comment promises it does not do.
    /// Positional reads bypass the buffer entirely and were measured four times faster warm and
    /// four thousand times less physical I/O cold.
    /// </para>
    /// <para>
    /// Every reason to stop sets <see cref="IsTruncated"/> and returns, so frames indexed before
    /// the problem stay playable. That is the whole point of the container.
    /// </para>
    /// </remarks>
    private void ScanFrames(long scanLimit)
    {
        Span<byte> frameHeader = stackalloc byte[RecordingFormat.FRAME_HEADER_LENGTH];
        var offset = (long)RecordingFormat.HEADER_LENGTH;
        var previousTimestampMs = int.MinValue;

        // Resolved once. Reading FileStream.SafeFileHandle flushes the stream, so asking for it
        // per frame would reintroduce exactly the per-frame syscall this avoids.
        var handle = (_stream as FileStream)?.SafeFileHandle;

        while (offset + RecordingFormat.FRAME_HEADER_LENGTH <= scanLimit)
        {
            if (_frames.Count >= RecordingFormat.MAX_FRAME_COUNT)
            {
                // Far more frames than ten minutes at thirty per second can produce. The file was
                // not written by this application, and indexing the rest would be the allocation
                // the per-frame length checks exist to prevent.
                IsTruncated = true;
                return;
            }

            ReadAt(handle, frameHeader, offset);

            if (!frameHeader.Slice(0, RecordingFormat.FRAME_MAGIC_LENGTH).SequenceEqual(RecordingFormat.FrameMagic))
            {
                IsTruncated = true;
                return;
            }

            var timestampMs = BinaryPrimitives.ReadInt32LittleEndian(
                frameHeader.Slice(RecordingFormat.FRAME_TIMESTAMP_OFFSET, RecordingFormat.FRAME_FIELD_LENGTH));
            var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(
                frameHeader.Slice(RecordingFormat.FRAME_LENGTH_OFFSET, RecordingFormat.FRAME_FIELD_LENGTH));
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(
                frameHeader.Slice(RecordingFormat.FRAME_CRC_OFFSET, RecordingFormat.FRAME_FIELD_LENGTH));

            // The format declares timestamps non-decreasing and FindFrameIndexAt is a binary
            // search that assumes it. An out-of-order file is corrupt by the format's own
            // definition, so it is stopped at rather than silently returning arbitrary frames.
            if (timestampMs < 0 || timestampMs < previousTimestampMs)
            {
                IsTruncated = true;
                return;
            }

            // Checked before the payload offset is even computed, so a hostile length can never
            // reach an allocation or a seek past the end of the file.
            if (payloadLength <= 0 || payloadLength > RecordingFormat.MAX_FRAME_PAYLOAD_BYTES)
            {
                IsTruncated = true;
                return;
            }

            var payloadOffset = offset + RecordingFormat.FRAME_HEADER_LENGTH;
            if (payloadOffset + payloadLength > scanLimit)
            {
                IsTruncated = true;
                return;
            }

            _frames.Add(new RecordingFrameInfo(payloadOffset, payloadLength, timestampMs, crc));
            previousTimestampMs = timestampMs;
            offset = payloadOffset + payloadLength;
        }

        // Leftover bytes that are too short to be a frame header mean the file was cut in the
        // middle of one. Exiting the loop silently would report a truncated file as intact.
        if (offset != scanLimit)
        {
            IsTruncated = true;
        }
    }

    /// <summary>Reads exactly <paramref name="destination"/>.Length bytes from <paramref name="offset"/>.</summary>
    /// <remarks>
    /// Uses <see cref="RandomAccess"/> when a file handle is available, because that is a
    /// positional read that neither moves the stream position nor discards its buffer. Any other
    /// stream — the <c>MemoryStream</c> the tests and the round-trip path use — falls back to
    /// seek and read.
    /// </remarks>
    private void ReadAt(SafeFileHandle? handle, Span<byte> destination, long offset)
    {
        if (handle == null)
        {
            _stream.Position = offset;
            _stream.ReadExactly(destination);
            return;
        }

        var read = 0;

        while (read < destination.Length)
        {
            var count = RandomAccess.Read(handle, destination.Slice(read), offset + read);
            if (count == 0)
            {
                throw new EndOfStreamException(
                    $"The recording ended {(destination.Length - read).ToString(CultureInfo.InvariantCulture)} bytes early.");
            }

            read += count;
        }
    }

    /// <summary>
    /// Duration for a recording with no trailer. The last timestamp plus one default frame
    /// interval, because the last frame was displayed for at least that long before the process
    /// died. Zero when nothing was indexed.
    /// </summary>
    /// <remarks>
    /// Saturating rather than wrapping: a crafted file whose last timestamp is
    /// <see cref="int.MaxValue"/> would otherwise produce a negative duration, which is then
    /// stored on the attachment row and displayed for the life of that attachment.
    /// </remarks>
    private int EstimateDuration()
    {
        if (_frames.Count == 0)
        {
            return 0;
        }

        var lastTimestamp = (long)_frames[^1].TimestampMs;
        return (int)Math.Min(lastTimestamp + RecordingFormat.GetFrameIntervalMs(RecordingFormat.DEFAULT_FPS), int.MaxValue);
    }
}
