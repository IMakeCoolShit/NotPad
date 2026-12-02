using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>Proves that what the writer wrote is exactly what the reader gets back.</summary>
/// <remarks>
/// <para>
/// The container is hand-rolled and byte-addressed, so the bug class here is an off-by-one in an
/// offset constant. Such a bug is invisible in a single-frame test — the first frame starts at
/// the header length either way — which is why every test below writes several frames of
/// differing sizes and checks payload bytes, not just counts.
/// </para>
/// <para>
/// <c>Duration_ComesFromTheTrailer_NotTheLastTimestamp</c> pins the decision that a recording
/// ending on ten motionless seconds still reports those seconds. Duplicate frames are elided, so
/// the last frame's timestamp is not the end of the recording, and treating it as such would cut
/// playback short exactly where the user was demonstrating a frozen UI.
/// </para>
/// </remarks>
public sealed class RecordingRoundTripTests
{
    private const int FRAME_WIDTH = 640;
    private const int FRAME_HEIGHT = 480;

    [Fact]
    public void WriteThenRead_HeaderFieldsSurvive()
    {
        var startedUtc = new DateTime(2026, 9, 9, 13, 33, 0, DateTimeKind.Utc);

        using MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, startedUtc, leaveOpen: true))
        {
            writer.WriteFrame(0, MakePayload(1, 32));
            writer.Complete(125);
        }

        stream.Position = 0;
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(FRAME_WIDTH, reader.Width);
        Assert.Equal(FRAME_HEIGHT, reader.Height);
        Assert.Equal(RecordingCodec.Jpeg, reader.Codec);
        Assert.Equal(startedUtc, reader.StartedUtc);
        Assert.Equal(DateTimeKind.Utc, reader.StartedUtc.Kind);
    }

    [Fact]
    public void WriteThenRead_EveryFramePayloadComesBackByteForByte()
    {
        var payloads = BuildVaryingPayloads(12);

        using var stream = WriteRecording(payloads, durationMs: 1500);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(payloads.Count, reader.FrameCount);
        Assert.True(reader.IsFinalized);
        Assert.False(reader.IsTruncated);

        for (var index = 0; index < payloads.Count; index++)
        {
            Assert.Equal(payloads[index], reader.ReadFramePayload(index));
        }
    }

    [Fact]
    public void WriteThenRead_TimestampsSurviveIncludingLargeGaps()
    {
        int[] timestamps = [0, 125, 250, 8000, 8125, 30000];

        using MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            foreach (var timestamp in timestamps)
            {
                writer.WriteFrame(timestamp, MakePayload((byte)(timestamp % 251), 64));
            }

            writer.Complete(30125);
        }

        stream.Position = 0;
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(timestamps, reader.Frames.Select(frame => frame.TimestampMs));
    }

    [Fact]
    public void Duration_ComesFromTheTrailer_NotTheLastTimestamp()
    {
        using MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            writer.WriteFrame(0, MakePayload(1, 16));
            writer.WriteFrame(200, MakePayload(2, 16));

            // Ten motionless seconds after the last distinct frame.
            writer.Complete(10200);
        }

        stream.Position = 0;
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(10200, reader.DurationMs);
        Assert.Equal(200, reader.Frames[^1].TimestampMs);
    }

    [Fact]
    public void ZeroFrameRecording_IsStillAValidFinalizedFile()
    {
        using MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            writer.Complete(0);
        }

        stream.Position = 0;
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.Equal(0, reader.FrameCount);
        Assert.True(reader.IsFinalized);
        Assert.False(reader.IsTruncated);
        Assert.Equal(0, reader.DurationMs);
    }

    [Fact]
    public void Writer_ReportsFrameCountAndByteSizeAsItGoes()
    {
        using MemoryStream stream = new();
        using var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true);

        Assert.Equal(0, writer.FrameCount);
        Assert.Equal(RecordingFormat.HEADER_LENGTH, writer.BytesWritten);

        writer.WriteFrame(0, MakePayload(7, 100));

        Assert.Equal(1, writer.FrameCount);
        Assert.Equal(RecordingFormat.HEADER_LENGTH + RecordingFormat.FRAME_HEADER_LENGTH + 100, writer.BytesWritten);

        writer.Complete(125);

        Assert.True(writer.IsCompleted);
        Assert.Equal(
            RecordingFormat.HEADER_LENGTH + RecordingFormat.FRAME_HEADER_LENGTH + 100 + RecordingFormat.TRAILER_LENGTH,
            writer.BytesWritten);
    }

    [Fact]
    public void Complete_CalledTwice_WritesOneTrailer()
    {
        using MemoryStream stream = new();
        using var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true);

        writer.WriteFrame(0, MakePayload(3, 24));
        writer.Complete(125);
        var lengthAfterFirst = stream.Length;
        writer.Complete(125);

        Assert.Equal(lengthAfterFirst, stream.Length);
    }

    [Fact]
    public void WriteFrame_AfterComplete_IsRejected()
    {
        using MemoryStream stream = new();
        using var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true);

        writer.Complete(0);

        Assert.Throws<InvalidOperationException>(() => writer.WriteFrame(0, MakePayload(1, 8)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(RecordingFormat.MAX_FRAME_PAYLOAD_BYTES + 1)]
    public void WriteFrame_PayloadOutsideTheAllowedRange_IsRejected(int payloadLength)
    {
        using MemoryStream stream = new();
        using var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true);

        Assert.Throws<ArgumentException>(() => writer.WriteFrame(0, new byte[payloadLength]));
    }

    [Theory]
    [InlineData(0, 100)]
    [InlineData(100, 0)]
    [InlineData(-1, 100)]
    public void Create_ImpossibleDimensions_IsRejected(int width, int height)
    {
        using MemoryStream stream = new();

        Assert.Throws<ArgumentException>(
            () => RecordingWriter.Create(stream, width, height, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true));
    }

    [Fact]
    public void HeaderIsOnDiskBeforeAnyFrameIsWritten()
    {
        using MemoryStream stream = new();
        using var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true);

        Assert.Equal(RecordingFormat.HEADER_LENGTH, stream.Length);
        Assert.True(RecordingHeader.TryRead(stream.ToArray(), out var header));
        Assert.Equal(FRAME_WIDTH, header.Width);
        Assert.False(header.IsFinalized, "the finalized flag is only set after the trailer is on disk");
    }

    [Fact]
    public void Complete_SetsTheFinalizedFlagInTheHeader()
    {
        using MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            writer.WriteFrame(0, MakePayload(9, 40));
            writer.Complete(125);
        }

        Assert.True(RecordingHeader.TryRead(stream.ToArray(), out var header));
        Assert.True(header.IsFinalized);
    }

    [Fact]
    public void OpenFile_ReadsARecordingFromDisk()
    {
        using TestEnvironment environment = new();
        var path = Path.Combine(environment.RootDirectory, "clip.nxrec");
        var payloads = BuildVaryingPayloads(4);

        using (var fileStream = File.Create(path))
        using (var writer = RecordingWriter.Create(fileStream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < payloads.Count; index++)
            {
                writer.WriteFrame(index * 125, payloads[index]);
            }

            writer.Complete(500);
        }

        using var reader = RecordingReader.OpenFile(path);

        Assert.Equal(4, reader.FrameCount);
        Assert.Equal(payloads[2], reader.ReadFramePayload(2));
    }

    private static MemoryStream WriteRecording(IReadOnlyList<byte[]> payloads, int durationMs)
    {
        MemoryStream stream = new();

        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < payloads.Count; index++)
            {
                writer.WriteFrame(index * 125, payloads[index]);
            }

            writer.Complete(durationMs);
        }

        stream.Position = 0;
        return stream;
    }

    /// <summary>Payloads of differing lengths, so an off-by-one in the offset arithmetic cannot hide.</summary>
    private static List<byte[]> BuildVaryingPayloads(int count)
    {
        List<byte[]> payloads = [];

        for (var index = 0; index < count; index++)
        {
            payloads.Add(MakePayload((byte)(index + 1), 17 + (index * 13)));
        }

        return payloads;
    }

    private static byte[] MakePayload(byte seed, int length)
    {
        var payload = new byte[length];

        for (var index = 0; index < length; index++)
        {
            payload[index] = (byte)(seed + index);
        }

        return payload;
    }
}
