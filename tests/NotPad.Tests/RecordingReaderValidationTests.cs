using System.Buffers.Binary;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>Covers hostile and malformed input, and the seek arithmetic the player depends on.</summary>
/// <remarks>
/// <para>
/// A <c>.nxrec</c> can be an arbitrary file: the installer registers the extension, so a
/// double-clicked file from anywhere lands here. The security property being pinned is that
/// <b>every length is validated against both the format ceiling and the remaining file length
/// before a single byte is allocated</b>. A crafted header claiming a two-gigabyte frame must
/// stop the scan, not attempt the allocation.
/// </para>
/// <para>
/// <c>FindFrameIndexAt</c> is tested at, before, between and past every timestamp because it
/// runs on a 16 ms timer during playback and an off-by-one there shows up as a recording that
/// plays one frame behind — subtle enough to be blamed on the recording rather than the player.
/// </para>
/// </remarks>
public sealed class RecordingReaderValidationTests
{
    private const int FRAME_WIDTH = 160;
    private const int FRAME_HEIGHT = 120;

    [Fact]
    public void Open_BytesThatAreNotARecording_Throws()
    {
        var notARecording = new byte[64];
        "this is a text file, not a recording"u8.CopyTo(notARecording);

        using MemoryStream stream = new(notARecording, writable: false);

        Assert.Throws<RecordingFormatException>(() => RecordingReader.Open(stream, leaveOpen: true));
    }

    [Fact]
    public void Open_FileShorterThanAHeader_Throws()
    {
        using MemoryStream stream = new(new byte[RecordingFormat.HEADER_LENGTH - 1], writable: false);

        Assert.Throws<RecordingFormatException>(() => RecordingReader.Open(stream, leaveOpen: true));
    }

    [Fact]
    public void Open_EmptyFile_Throws()
    {
        using MemoryStream stream = new([], writable: false);

        Assert.Throws<RecordingFormatException>(() => RecordingReader.Open(stream, leaveOpen: true));
    }

    [Fact]
    public void Open_FutureMajorVersion_IsRefused()
    {
        var bytes = BuildRecording(4);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8, 2), RecordingFormat.VERSION_MAJOR + 1);

        using MemoryStream stream = new(bytes, writable: false);

        var exception = Assert.Throws<RecordingFormatException>(() => RecordingReader.Open(stream, leaveOpen: true));

        Assert.Contains("format version", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Open_FutureMinorVersion_IsAccepted()
    {
        var bytes = BuildRecording(4);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(10, 2), (ushort)(RecordingFormat.VERSION_MINOR + 7));

        using MemoryStream stream = new(bytes, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(4, reader.FrameCount);
    }

    [Fact]
    public void Open_ImpossibleDimensionsInTheHeader_IsRefused()
    {
        var bytes = BuildRecording(2);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(12, 4), 0);

        using MemoryStream stream = new(bytes, writable: false);

        Assert.Throws<RecordingFormatException>(() => RecordingReader.Open(stream, leaveOpen: true));
    }

    [Fact]
    public void Open_AbsurdPayloadLength_StopsTheScanInsteadOfAllocating()
    {
        var bytes = BuildRecording(5);

        // Claim a two-gigabyte payload for frame 2. The reader must refuse it on the length check
        // rather than trying to seek or allocate.
        var frameOffset = FrameRecordOffset(2);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(frameOffset + 8, 4), int.MaxValue);

        using MemoryStream stream = new(bytes, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(2, reader.FrameCount);
        Assert.True(reader.IsTruncated);
    }

    [Fact]
    public void Open_NegativePayloadLength_StopsTheScan()
    {
        var bytes = BuildRecording(5);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(FrameRecordOffset(1) + 8, 4), -128);

        using MemoryStream stream = new(bytes, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(1, reader.FrameCount);
        Assert.True(reader.IsTruncated);
    }

    [Fact]
    public void Open_WrongFrameMagic_StopsTheScan()
    {
        var bytes = BuildRecording(5);
        bytes[FrameRecordOffset(3)] = 0x00;

        using MemoryStream stream = new(bytes, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(3, reader.FrameCount);
        Assert.True(reader.IsTruncated);
    }

    [Fact]
    public void ReadFramePayload_CorruptedPayload_ThrowsOnlyWhenThatFrameIsRead()
    {
        var bytes = BuildRecording(5);

        // Flip a byte inside frame 3's payload, leaving its length and stored CRC alone.
        bytes[FrameRecordOffset(3) + RecordingFormat.FRAME_HEADER_LENGTH + 4] ^= 0xFF;

        using MemoryStream stream = new(bytes, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(5, reader.FrameCount);
        Assert.False(reader.IsTruncated, "a bad payload is invisible to the scan, which never hashes anything");

        for (var index = 0; index < 5; index++)
        {
            if (index == 3)
            {
                Assert.Throws<RecordingFormatException>(() => reader.ReadFramePayload(index));
            }
            else
            {
                Assert.NotEmpty(reader.ReadFramePayload(index));
            }
        }
    }

    [Fact]
    public void ReadFramePayload_ChecksumFailure_CarriesTheByteOffset()
    {
        var bytes = BuildRecording(3);
        bytes[FrameRecordOffset(1) + RecordingFormat.FRAME_HEADER_LENGTH] ^= 0x5A;

        using MemoryStream stream = new(bytes, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        var exception = Assert.Throws<RecordingFormatException>(() => reader.ReadFramePayload(1));

        Assert.Equal(reader.Frames[1].PayloadOffset, exception.Offset);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    [InlineData(int.MaxValue)]
    public void ReadFramePayload_IndexOutOfRange_Throws(int index)
    {
        using MemoryStream stream = new(BuildRecording(5), writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Throws<ArgumentOutOfRangeException>(() => reader.ReadFramePayload(index));
    }

    [Theory]
    [InlineData(-500, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(124, 0)]
    [InlineData(125, 1)]
    [InlineData(126, 1)]
    [InlineData(249, 1)]
    [InlineData(250, 2)]
    [InlineData(499, 3)]
    [InlineData(500, 4)]
    [InlineData(100000, 4)]
    public void FindFrameIndexAt_ReturnsTheGreatestTimestampNotAfterTheGivenTime(int elapsedMs, int expectedIndex)
    {
        using MemoryStream stream = new(BuildRecording(5), writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(expectedIndex, reader.FindFrameIndexAt(elapsedMs));
    }

    [Fact]
    public void FindFrameIndexAt_EmptyRecording_ReturnsZero()
    {
        using MemoryStream stream = new(BuildRecording(0), writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(0, reader.FindFrameIndexAt(1234));
    }

    [Fact]
    public void FindFrameIndexAt_NonUniformTimestamps_LandsOnTheRightSideOfEveryGap()
    {
        int[] timestamps = [0, 40, 5000, 5040, 12000];

        using MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            foreach (var timestamp in timestamps)
            {
                writer.WriteFrame(timestamp, [1, 2, 3, 4]);
            }

            writer.Complete(12040);
        }

        stream.Position = 0;
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(1, reader.FindFrameIndexAt(4999));
        Assert.Equal(2, reader.FindFrameIndexAt(5000));
        Assert.Equal(3, reader.FindFrameIndexAt(11999));
        Assert.Equal(4, reader.FindFrameIndexAt(12000));
    }

    [Fact]
    public void OpenFile_HeaderThatFailsValidation_DoesNotLeaveTheFileLocked()
    {
        using TestEnvironment environment = new();
        var path = Path.Combine(environment.RootDirectory, "not-a-recording.nxrec");
        File.WriteAllBytes(path, new byte[64]);

        Assert.Throws<RecordingFormatException>(() => RecordingReader.OpenFile(path));

        // If the failed open had leaked its handle, this delete would throw on Windows.
        File.Delete(path);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Open_MoreFramesThanTheFormatAllows_StopsAtTheCapAndReportsTruncation()
    {
        // Per-frame lengths were always validated; the number of frames was not. A minimal frame
        // is 17 bytes, so a file at the 256 MB import ceiling built entirely of them indexed about
        // 15.8 million of them — roughly 380 MB of index settled and 760 MB while it doubled.
        var recording = BuildMinimalFrames(RecordingFormat.MAX_FRAME_COUNT + 100);

        using MemoryStream stream = new(recording, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(RecordingFormat.MAX_FRAME_COUNT, reader.FrameCount);
        Assert.True(reader.IsTruncated, "stopping at the cap is a tail problem, and every tail problem sets IsTruncated");
    }

    [Fact]
    public void Open_DecreasingTimestamps_StopsAtTheOffendingFrame()
    {
        // The format declares timestamps non-decreasing and FindFrameIndexAt is a binary search
        // that assumes it. An out-of-order file used to be accepted and then silently returned
        // arbitrary frames for every seek.
        var recording = BuildRecording(4);
        var offendingTimestamp = FrameRecordOffset(2) + RecordingFormat.FRAME_TIMESTAMP_OFFSET;
        BinaryPrimitives.WriteInt32LittleEndian(recording.AsSpan(offendingTimestamp, 4), 10);

        using MemoryStream stream = new(recording, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(2, reader.FrameCount);
        Assert.True(reader.IsTruncated);
    }

    [Fact]
    public void Open_NegativeTimestamp_StopsAtTheOffendingFrame()
    {
        var recording = BuildRecording(3);
        BinaryPrimitives.WriteInt32LittleEndian(
            recording.AsSpan(FrameRecordOffset(0) + RecordingFormat.FRAME_TIMESTAMP_OFFSET, 4), -1);

        using MemoryStream stream = new(recording, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(0, reader.FrameCount);
        Assert.True(reader.IsTruncated);
    }

    [Fact]
    public void Open_PartialFrameHeaderAtTheEnd_ReportsTruncation()
    {
        // Ten trailing bytes: too few to be a frame header. The scan loop simply exited, so a file
        // cut in the middle of a frame header claimed to be intact.
        var recording = BuildRecording(2);
        var withTail = new byte[recording.Length - RecordingFormat.TRAILER_LENGTH + 10];
        recording.AsSpan(0, recording.Length - RecordingFormat.TRAILER_LENGTH).CopyTo(withTail);

        using MemoryStream stream = new(withTail, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(2, reader.FrameCount);
        Assert.False(reader.IsFinalized);
        Assert.True(reader.IsTruncated, "a file cut inside a frame header is truncated, whatever the frames before it say");
    }

    [Fact]
    public void EstimateDuration_LastTimestampAtIntMaxValue_SaturatesRatherThanWrappingNegative()
    {
        // The unchecked addition wrapped to about minus two billion, and a non-finalized import
        // wrote that straight into attachments.duration_ms where it was displayed thereafter.
        var recording = BuildRecording(1);
        var withoutTrailer = recording.AsSpan(0, recording.Length - RecordingFormat.TRAILER_LENGTH).ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(
            withoutTrailer.AsSpan(FrameRecordOffset(0) + RecordingFormat.FRAME_TIMESTAMP_OFFSET, 4), int.MaxValue);

        using MemoryStream stream = new(withoutTrailer, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(int.MaxValue, reader.DurationMs);
    }

    [Fact]
    public void ReadMetadata_FinalizedRecording_AnswersFromTheHeaderAndTrailer()
    {
        using TestEnvironment environment = new();
        var path = Path.Combine(environment.RootDirectory, "clip.nxrec");
        File.WriteAllBytes(path, BuildRecording(5));

        var metadata = RecordingReader.ReadMetadata(path);

        Assert.Equal(FRAME_WIDTH, metadata.Width);
        Assert.Equal(FRAME_HEIGHT, metadata.Height);
        Assert.Equal(5 * 125, metadata.DurationMs);
        Assert.Equal(5, metadata.FrameCount);
        Assert.True(metadata.IsFinalized);
    }

    [Fact]
    public void ReadMetadata_FileThatIsNotARecording_Throws()
    {
        using TestEnvironment environment = new();
        var path = Path.Combine(environment.RootDirectory, "not-a-recording.nxrec");
        File.WriteAllBytes(path, new byte[64]);

        Assert.Throws<RecordingFormatException>(() => RecordingReader.ReadMetadata(path));
    }

    [Fact]
    public void ReadFirstFramePayload_ReturnsFrameZeroWithoutIndexingTheRest()
    {
        using TestEnvironment environment = new();
        var path = Path.Combine(environment.RootDirectory, "clip.nxrec");
        File.WriteAllBytes(path, BuildRecording(6));

        var payload = RecordingReader.ReadFirstFramePayload(path);

        Assert.NotNull(payload);
        Assert.Equal<byte[]>([0, 1, 2, 3, 4, 5, 6, 7], payload);
    }

    [Fact]
    public void ReadFirstFramePayload_RecordingWithNoFrames_ReturnsNull()
    {
        using TestEnvironment environment = new();
        var path = Path.Combine(environment.RootDirectory, "empty.nxrec");
        File.WriteAllBytes(path, BuildRecording(0));

        Assert.Null(RecordingReader.ReadFirstFramePayload(path));
    }

    private static int FrameRecordOffset(int frameIndex) =>
        RecordingFormat.HEADER_LENGTH + (frameIndex * (RecordingFormat.FRAME_HEADER_LENGTH + 8));

    /// <summary>A finalized recording of <paramref name="frameCount"/> eight-byte frames at 125 ms apart.</summary>
    private static byte[] BuildRecording(int frameCount)
    {
        using MemoryStream stream = new();

        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < frameCount; index++)
            {
                writer.WriteFrame(index * 125, [(byte)index, 1, 2, 3, 4, 5, 6, 7]);
            }

            writer.Complete(frameCount * 125);
        }

        return stream.ToArray();
    }

    /// <summary>
    /// A non-finalized recording of <paramref name="frameCount"/> one-byte frames: the smallest
    /// valid frame record the format admits, at 17 bytes each.
    /// </summary>
    private static byte[] BuildMinimalFrames(int frameCount)
    {
        using MemoryStream stream = new();

        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < frameCount; index++)
            {
                // Every timestamp is zero, which is legal: non-decreasing, not increasing.
                writer.WriteFrame(0, [0x01]);
            }
        }

        return stream.ToArray();
    }
}
