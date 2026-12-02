using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>The proof that the container survives being killed mid-write.</summary>
/// <remarks>
/// <para>
/// <b>This is the test that justifies hand-rolling a binary format instead of writing a ZIP of
/// JPEGs.</b> A ZIP puts its central directory at the end of the file: kill the process while
/// recording and the archive has no directory, so not one frame is recoverable. This app exists
/// for bug hunting and the application dying is frequently the very thing being recorded, so
/// losing the recording at that exact moment would defeat the feature.
/// </para>
/// <para>
/// Every test below writes a complete recording, chops the file at an arbitrary byte, and
/// asserts that the header still parses, the truncation is reported, and every frame before the
/// cut reads back intact. If this file ever fails, the format has lost the one property it was
/// chosen for.
/// </para>
/// </remarks>
public sealed class RecordingTruncationTests
{
    private const int FRAME_WIDTH = 320;
    private const int FRAME_HEIGHT = 240;
    private const int FRAME_COUNT = 20;
    private const int PAYLOAD_LENGTH = 100;
    private const int FRAME_RECORD_LENGTH = RecordingFormat.FRAME_HEADER_LENGTH + PAYLOAD_LENGTH;

    [Fact]
    public void TruncatedInsideAFramePayload_EveryEarlierFrameStillReads()
    {
        var complete = BuildCompleteRecording();

        // Cut 40 bytes into the payload of frame 15 — mid-frame, not on any boundary.
        var cut = RecordingFormat.HEADER_LENGTH + (15 * FRAME_RECORD_LENGTH) + RecordingFormat.FRAME_HEADER_LENGTH + 40;

        using var reader = OpenTruncated(complete, cut);

        Assert.False(reader.IsFinalized);
        Assert.True(reader.IsTruncated);
        Assert.Equal(15, reader.FrameCount);

        for (var index = 0; index < 15; index++)
        {
            Assert.Equal(MakePayload((byte)index), reader.ReadFramePayload(index));
        }
    }

    [Fact]
    public void TruncatedInsideAFrameHeader_StopsCleanlyAtTheLastWholeFrame()
    {
        var complete = BuildCompleteRecording();

        // Eight bytes into frame 7's sixteen-byte header.
        var cut = RecordingFormat.HEADER_LENGTH + (7 * FRAME_RECORD_LENGTH) + 8;

        using var reader = OpenTruncated(complete, cut);

        Assert.True(reader.IsTruncated);
        Assert.Equal(7, reader.FrameCount);
        Assert.Equal(MakePayload(6), reader.ReadFramePayload(6));
    }

    [Fact]
    public void TruncatedExactlyOnAFrameBoundary_KeepsEveryWholeFrame()
    {
        var complete = BuildCompleteRecording();
        var cut = RecordingFormat.HEADER_LENGTH + (10 * FRAME_RECORD_LENGTH);

        using var reader = OpenTruncated(complete, cut);

        Assert.Equal(10, reader.FrameCount);
        Assert.False(reader.IsFinalized);
        Assert.Equal(MakePayload(9), reader.ReadFramePayload(9));

        // The scan itself found nothing broken — the cut fell on a boundary — but the header flag
        // says the recording was completed and no trailer is there to back that up. That
        // disagreement is itself evidence the tail was lost, so it is reported.
        Assert.True(reader.IsTruncated);
    }

    [Fact]
    public void KilledMidRecording_OnAFrameBoundary_IsNotReportedAsTruncated()
    {
        // The real crash case: Complete never ran, so the finalized flag was never set and the
        // file is exactly what a process death after N whole frames leaves behind.
        using MemoryStream stream = new();

        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < 6; index++)
            {
                writer.WriteFrame(index * 125, MakePayload((byte)index));
            }
        }

        using MemoryStream reopened = new(stream.ToArray(), writable: false);
        using var reader = RecordingReader.Open(reopened, leaveOpen: true);

        Assert.Equal(6, reader.FrameCount);
        Assert.False(reader.IsFinalized);
        Assert.False(reader.IsTruncated, "nothing was lost mid-frame; the recording simply stopped");
        Assert.Equal(MakePayload(5), reader.ReadFramePayload(5));
    }

    [Fact]
    public void TruncatedToTheHeaderAlone_OpensWithNoFrames()
    {
        var complete = BuildCompleteRecording();

        using var reader = OpenTruncated(complete, RecordingFormat.HEADER_LENGTH);

        Assert.Equal(0, reader.FrameCount);
        Assert.False(reader.IsFinalized);
        Assert.Equal(0, reader.DurationMs);
        Assert.Equal(FRAME_WIDTH, reader.Width);
    }

    [Fact]
    public void TruncatedRecording_DurationIsEstimatedFromTheLastFrame()
    {
        var complete = BuildCompleteRecording();
        var cut = RecordingFormat.HEADER_LENGTH + (5 * FRAME_RECORD_LENGTH);

        using var reader = OpenTruncated(complete, cut);

        var lastTimestamp = reader.Frames[^1].TimestampMs;

        Assert.True(
            reader.DurationMs > lastTimestamp,
            "the last frame was on screen for at least one interval before the process died");
    }

    [Fact]
    public void TruncatedInsideTheTrailer_IsNotMistakenForFinalized()
    {
        var complete = BuildCompleteRecording();

        using var reader = OpenTruncated(complete, complete.Length - 6);

        Assert.False(reader.IsFinalized, "a partial trailer must never be accepted as a complete one");
        Assert.Equal(FRAME_COUNT, reader.FrameCount);
    }

    [Fact]
    public void CorruptedTrailerCrc_FallsBackToTheScan()
    {
        var complete = BuildCompleteRecording();

        // Flip a bit inside the trailer's frame-count field, leaving its magic intact.
        complete[^20] ^= 0xFF;

        using MemoryStream stream = new(complete, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.False(reader.IsFinalized);
        Assert.Equal(FRAME_COUNT, reader.FrameCount);
    }

    [Fact]
    public void TrailerClaimingMoreFramesThanExist_IsReportedAsTruncated()
    {
        var complete = BuildCompleteRecording();

        // Rebuild a valid trailer that lies about the frame count: valid magic, valid CRC.
        RecordingTrailer inflated = new(FRAME_COUNT + 5, 3000, RecordingFormat.FIRST_FRAME_OFFSET);
        inflated.WriteTo(complete.AsSpan(complete.Length - RecordingFormat.TRAILER_LENGTH));

        using MemoryStream stream = new(complete, writable: false);
        using var reader = RecordingReader.Open(stream, leaveOpen: true);

        Assert.True(reader.IsFinalized);
        Assert.True(reader.IsTruncated, "the scan is the authority; a trailer that overcounts means the tail was lost");
        Assert.Equal(FRAME_COUNT, reader.FrameCount);
    }

    private static RecordingReader OpenTruncated(byte[] complete, int length)
    {
        MemoryStream stream = new(complete, 0, length, writable: false);
        return RecordingReader.Open(stream, leaveOpen: false);
    }

    private static byte[] BuildCompleteRecording()
    {
        using MemoryStream stream = new();

        using (var writer = RecordingWriter.Create(stream, FRAME_WIDTH, FRAME_HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < FRAME_COUNT; index++)
            {
                writer.WriteFrame(index * 125, MakePayload((byte)index));
            }

            writer.Complete(FRAME_COUNT * 125);
        }

        return stream.ToArray();
    }

    private static byte[] MakePayload(byte seed)
    {
        var payload = new byte[PAYLOAD_LENGTH];

        for (var index = 0; index < PAYLOAD_LENGTH; index++)
        {
            payload[index] = (byte)(seed + index);
        }

        return payload;
    }
}
