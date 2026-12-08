using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>Cutting a .nxrec by copying frames: the right frames, at the right times, byte for byte.</summary>
/// <remarks>
/// The bug class is a frame shown at the wrong moment after a cut, or the wrong picture at a cut-in because the frame
/// on screen there was stamped earlier. Payloads are distinct per frame, so every assertion can say which source
/// frame landed where.
/// </remarks>
public sealed class NxrecCutterTests
{
    private const int WIDTH = 64;
    private const int HEIGHT = 48;
    private const int FRAME_SPACING_MS = 100;
    private const int FRAME_COUNT = 20;
    private const int DURATION_MS = FRAME_COUNT * FRAME_SPACING_MS;

    [Fact]
    public void Whole_CopiesEveryFrameAndDuration()
    {
        using var source = OpenSource(EvenTimestamps(), DURATION_MS);

        var (result, output) = Cut(source, EditDecisionList.Whole(DURATION_MS));

        using (output)
        {
            Assert.Equal(new NxrecCutResult(FRAME_COUNT, DURATION_MS, WIDTH, HEIGHT), result);
            Assert.Equal(EvenTimestamps(), output.Frames.Select(frame => frame.TimestampMs));
            Assert.Equal(DURATION_MS, output.DurationMs);
        }
    }

    [Fact]
    public void TrimStart_FirstFrameIsTheOneOnScreenAtZero()
    {
        using var source = OpenSource(EvenTimestamps(), DURATION_MS);

        var (_, output) = Cut(source, EditDecisionList.Whole(DURATION_MS).Trim(250, DURATION_MS));

        using (output)
        {
            // Frame 2 (stamped 200) is on screen at 250, so it opens the result at 0; frame 3 follows at 50.
            Assert.Equal(PayloadFor(2), output.ReadFramePayload(0));
            Assert.Equal(0, output.Frames[0].TimestampMs);
            Assert.Equal(PayloadFor(3), output.ReadFramePayload(1));
            Assert.Equal(50, output.Frames[1].TimestampMs);
            Assert.Equal(DURATION_MS - 250, output.DurationMs);
        }
    }

    [Fact]
    public void TrimEnd_DropsLaterFrames()
    {
        using var source = OpenSource(EvenTimestamps(), DURATION_MS);

        var (result, output) = Cut(source, EditDecisionList.Whole(DURATION_MS).Trim(0, 500));

        using (output)
        {
            Assert.Equal(5, result.FrameCount);
            Assert.Equal([0, 100, 200, 300, 400], output.Frames.Select(frame => frame.TimestampMs));
            Assert.Equal(500, output.DurationMs);
        }
    }

    [Fact]
    public void CutMiddle_ShiftsLaterTimestampsByTheRemovedLength()
    {
        using var source = OpenSource(EvenTimestamps(), DURATION_MS);

        var (_, output) = Cut(source, EditDecisionList.Whole(DURATION_MS).Cut(500, 1_500));

        using (output)
        {
            List<int> expected = [0, 100, 200, 300, 400, 500, 600, 700, 800, 900];
            Assert.Equal(expected, output.Frames.Select(frame => frame.TimestampMs));
            Assert.Equal(PayloadFor(15), output.ReadFramePayload(5));
            Assert.Equal(DURATION_MS - 1_000, output.DurationMs);
        }
    }

    [Fact]
    public void PayloadsAreByteIdentical()
    {
        using var source = OpenSource(EvenTimestamps(), DURATION_MS);

        var (_, output) = Cut(source, EditDecisionList.Whole(DURATION_MS).Cut(300, 700));

        using (output)
        {
            int[] sourceIndices = [0, 1, 2, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19];
            for (var index = 0; index < sourceIndices.Length; index++)
            {
                Assert.Equal(PayloadFor(sourceIndices[index]), output.ReadFramePayload(index));
            }
        }
    }

    [Fact]
    public void Result_IsFinalizedAndReadable()
    {
        using var source = OpenSource(EvenTimestamps(), DURATION_MS);

        var (_, output) = Cut(source, EditDecisionList.Whole(DURATION_MS).Trim(100, 900));

        using (output)
        {
            Assert.True(output.IsFinalized);
            Assert.False(output.IsTruncated);
            Assert.Equal(WIDTH, output.Width);
            Assert.Equal(HEIGHT, output.Height);
        }
    }

    [Fact]
    public void NonUniformTimestamps_AFrameHeldAcrossTheCutIn_IsReEmittedAtZero()
    {
        // A still screen: frame 1 stays up from 100 ms to 3 s.
        using var source = OpenSource([0, 100, 3_000, 3_100], 4_000);

        var (_, output) = Cut(source, EditDecisionList.Whole(4_000).Cut(0, 2_000));

        using (output)
        {
            Assert.Equal([0, 1_000, 1_100], output.Frames.Select(frame => frame.TimestampMs));
            Assert.Equal(PayloadFor(1), output.ReadFramePayload(0));
            Assert.Equal(2_000, output.DurationMs);
        }
    }

    [Fact]
    public void Cancelled_Throws_OperationCanceledException()
    {
        using var source = OpenSource(EvenTimestamps(), DURATION_MS);
        using MemoryStream destination = new();

        Assert.Throws<OperationCanceledException>(
            () => NxrecCutter.Cut(source, EditDecisionList.Whole(DURATION_MS), destination, null, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void CorruptFrame_ThrowsRecordingFormatException()
    {
        var stream = WriteSource(EvenTimestamps(), DURATION_MS);
        using (var probe = RecordingReader.Open(stream, leaveOpen: true))
        {
            stream.GetBuffer()[probe.Frames[3].PayloadOffset] ^= 0xFF;
        }

        stream.Position = 0;
        using var source = RecordingReader.Open(stream);
        using MemoryStream destination = new();

        Assert.Throws<RecordingFormatException>(
            () => NxrecCutter.Cut(source, EditDecisionList.Whole(DURATION_MS), destination, null, CancellationToken.None));
    }

    [Fact]
    public void EditForADifferentLength_IsRefused()
    {
        using var source = OpenSource(EvenTimestamps(), DURATION_MS);
        using MemoryStream destination = new();

        Assert.Throws<RecordingEditException>(
            () => NxrecCutter.Cut(source, EditDecisionList.Whole(DURATION_MS * 3), destination, null, CancellationToken.None));
    }

    [Fact]
    public void Progress_ReachesOne()
    {
        using var source = OpenSource(EvenTimestamps(), DURATION_MS);
        using MemoryStream destination = new();
        List<double> reports = [];

        NxrecCutter.Cut(source, EditDecisionList.Whole(DURATION_MS), destination, new SynchronousProgress(reports.Add), CancellationToken.None);

        Assert.Equal(1, reports[^1]);
        Assert.All(reports, value => Assert.InRange(value, 0, 1));
    }

    private static List<int> EvenTimestamps() => [.. Enumerable.Range(0, FRAME_COUNT).Select(index => index * FRAME_SPACING_MS)];

    private static byte[] PayloadFor(int index) => [.. Enumerable.Range(0, 8 + index).Select(offset => (byte)(index * 7 + offset))];

    private static MemoryStream WriteSource(IReadOnlyList<int> timestamps, int durationMs)
    {
        MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, WIDTH, HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < timestamps.Count; index++)
            {
                writer.WriteFrame(timestamps[index], PayloadFor(index));
            }

            writer.Complete(durationMs);
        }

        stream.Position = 0;
        return stream;
    }

    private static RecordingReader OpenSource(IReadOnlyList<int> timestamps, int durationMs) =>
        RecordingReader.Open(WriteSource(timestamps, durationMs));

    private static (NxrecCutResult Result, RecordingReader Output) Cut(RecordingReader source, EditDecisionList edits)
    {
        MemoryStream destination = new();
        var result = NxrecCutter.Cut(source, edits, destination, null, CancellationToken.None);
        destination.Position = 0;
        return (result, RecordingReader.Open(destination));
    }

    /// <summary>Reports on the calling thread, unlike <see cref="Progress{T}"/>, so the test can read the values at once.</summary>
    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
