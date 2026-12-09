using System.Globalization;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Parts played in another order than recorded: the edit's order, what follows from it (the result's clock, joins,
/// playback), putting a moved part back, and real saves whose pictures show the parts in the new order.
/// </summary>
public sealed class RearrangedPartsTests
{
    private const int CLIP_SECONDS = 9;
    private const int CLIP_MS = CLIP_SECONDS * 1_000;
    private const int WIDTH = 160;
    private const int HEIGHT = 120;
    private const int FRAME_SPACING_MS = 100;

    private static readonly TimeRange _first = new(0, 3_000);
    private static readonly TimeRange _middle = new(3_000, 6_000);
    private static readonly TimeRange _last = new(6_000, 9_000);

    [Fact]
    public void MovePart_ToTheStart_PlaysItFirst_TheRestInOrder()
    {
        var edits = ThreeParts().MovePart(_last, 0);

        Assert.True(edits.IsReordered);
        Assert.True(edits.HasChanges);
        Assert.Equal([_last, _first, _middle], edits.PartOrder);
        Assert.Equal([_last, new TimeRange(0, 6_000)], edits.Runs);
        Assert.Equal([0L, 3_000L], edits.JoinPoints);
        Assert.Equal(CLIP_MS, edits.ResultDurationMs);
        Assert.Equal(0, edits.ToResultMs(6_000));
        Assert.Equal(3_000, edits.ToResultMs(0));
        Assert.Equal(7_000, edits.ToResultMs(4_000));
        Assert.Equal(6_500, edits.ToSourceMs(500));
        Assert.Equal(6_000, edits.ToSourceMs(CLIP_MS));
        Assert.Equal([_last], edits.MovedParts);
        Assert.Equal(_last, edits.PartOrder[0]);
    }

    [Fact]
    public void PutBack_ReturnsTheMovedPart_AndInRecordedOrderUndoesAll()
    {
        var edits = ThreeParts().MovePart(_last, 0).MovePart(_middle, 0);
        Assert.Equal([_middle, _last, _first], edits.PartOrder);

        var back = edits.PutBack(edits.MovedParts[0]);
        Assert.True(back.PartOrder.Count == 3);
        Assert.True(back.MovedParts.Count < edits.MovedParts.Count);
        Assert.False(edits.InRecordedOrder().IsReordered);
        Assert.True(edits.InRecordedOrder().IsSameEdit(ThreeParts()));
    }

    [Fact]
    public void SplittingAMovedPart_KeepsBothHalvesWhereItPlays()
    {
        var edits = ThreeParts().MovePart(_last, 0).Split(7_500);

        Assert.Equal([new TimeRange(6_000, 7_500), new TimeRange(7_500, 9_000), _first, _middle], edits.PartOrder);
        Assert.Equal(0, edits.ToResultMs(6_000));
    }

    [Fact]
    public void CuttingAPart_KeepsTheOrderOfTheOthers()
    {
        var edits = ThreeParts().MovePart(_last, 0).Cut(1_000, 2_000);

        Assert.Equal(_last, edits.PartOrder[0]);
        Assert.Equal(CLIP_MS - 1_000, edits.ResultDurationMs);
        Assert.Equal(3_000, edits.ToResultMs(0));
        Assert.Equal(4_000, edits.ToResultMs(2_000));
    }

    [Fact]
    public void Transition_AtAJoinMadeByMoving_IsKept_AndShortensTheResult()
    {
        var edits = ThreeParts().MovePart(_last, 0).WithTransition(0, TransitionKind.Crossfade, 500);

        var transition = Assert.Single(edits.Transitions);
        Assert.Equal(0, transition.AtMs);
        Assert.Equal(CLIP_MS - 500, edits.ResultDurationMs);
        Assert.Contains("xfade", string.Join(' ', Mp4Cutter.BuildArguments("in.mp4", edits, true, "libx264", "out.mp4")), StringComparison.Ordinal);
    }

    [Fact]
    public void Playback_FromAMovedPart_PlaysOnInTheNewOrder_AndTheClockJumpsBetweenParts()
    {
        var edits = ThreeParts().MovePart(_last, 0);

        Assert.Equal([new TimeRange(7_000, 9_000), new TimeRange(0, 6_000)], PlaybackSegments.From(edits, 7_000));
        Assert.Equal([new TimeRange(4_000, 6_000)], PlaybackSegments.From(edits, 4_000));
        Assert.Equal(7_100, edits.NextPlayedMs(7_000, 7_100));
        Assert.Equal(0, edits.NextPlayedMs(8_990, 9_010));
        Assert.Null(edits.NextPlayedMs(5_990, 6_010));
    }

    [Fact]
    public void Unchanged_PartsInRecordedOrder_AreNotReordered()
    {
        var edits = ThreeParts();

        Assert.False(edits.IsReordered);
        Assert.Equal(edits.Kept, edits.Runs);
        Assert.Empty(edits.MovedParts);
        Assert.Same(edits, edits.MovePart(new TimeRange(1, 2), 0));
        Assert.True(edits.MovePart(_first, 0).IsSameEdit(edits));
    }

    [Fact]
    public Task Mp4_SavedInTheNewOrder_ShowsTheMovedPartFirstAsync() =>
        WithClipAsync(async (source, directory) =>
        {
            var edits = ThreeParts().MovePart(_last, 0);
            var saved = Path.Combine(directory, "moved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

            var result = await cutter.CutAsync(TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Best), saved, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            Assert.InRange(result.DurationMs, CLIP_MS - 200, CLIP_MS + 200);

            // The picture brightens with recorded time, so each moment of the result says which part it came from.
            foreach (var resultMs in (long[])[1_000, 4_000, 7_500])
            {
                var expected = await GrabLumaAsync(source, edits.ToSourceMs(resultMs), directory);
                var shown = await GrabLumaAsync(saved, resultMs, directory);
                Assert.True(
                    Math.Abs(shown - expected) <= 8,
                    string.Create(CultureInfo.InvariantCulture, $"At {resultMs} ms the picture is {shown}, from {edits.ToSourceMs(resultMs)} ms it should be {expected}."));
            }
        });

    [Fact]
    public void Nxrec_SavedInTheNewOrder_ShowsTheMovedPartFirst()
    {
        var edits = ThreeParts().MovePart(_last, 0);
        using var source = RecordingReader.Open(WriteNxrec());
        MemoryStream destination = new();

        var result = NxrecCutter.Cut(source, edits, destination, null, CancellationToken.None);

        destination.Position = 0;
        using var saved = RecordingReader.Open(destination);
        Assert.Equal(CLIP_MS, result.DurationMs);
        SkiaImageCodec codec = new();
        foreach (var resultMs in (int[])[500, 3_500, 7_000])
        {
            using var shown = codec.Decode(saved.ReadFramePayload(saved.FindFrameIndexAt(resultMs)));
            Assert.InRange(shown.Bgra[0], LumaAt(edits.ToSourceMs(resultMs)) - 2, LumaAt(edits.ToSourceMs(resultMs)) + 2);
        }
    }

    /// <summary>The whole clip split into three parts of three seconds.</summary>
    private static EditDecisionList ThreeParts() => EditDecisionList.Whole(CLIP_MS).Split(3_000).Split(6_000);

    /// <summary>The top-left brightness at <paramref name="ms"/>: it climbs a step every 100 ms.</summary>
    private static byte LumaAt(long ms) => (byte)Math.Min(255, 16 + (ms / 40));

    private static MemoryStream WriteNxrec()
    {
        SkiaImageCodec codec = new();
        MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, WIDTH, HEIGHT, RecordingCodec.Png, DateTime.UtcNow, leaveOpen: true))
        {
            var bgra = new byte[WIDTH * HEIGHT * 4];
            for (var ms = 0; ms < CLIP_MS; ms += FRAME_SPACING_MS)
            {
                var luma = LumaAt(ms);
                for (var at = 0; at < bgra.Length; at += 4)
                {
                    (bgra[at], bgra[at + 1], bgra[at + 2], bgra[at + 3]) = (luma, luma, luma, 255);
                }

                writer.WriteFrame(ms, codec.EncodePng(bgra, WIDTH, HEIGHT, WIDTH * 4, 0));
            }

            writer.Complete(CLIP_MS);
        }

        stream.Position = 0;
        return stream;
    }

    private static async Task<double> GrabLumaAsync(string path, long atMs, string directory)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".raw");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-ss", FfmpegProcess.Seconds(atMs), "-i", path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        var bytes = await File.ReadAllBytesAsync(raw);
        return bytes.Average(value => (double)value);
    }

    private static async Task WithClipAsync(Func<string, string, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "rec.mp4");
            var picture = string.Create(
                CultureInfo.InvariantCulture,
                $"color=c=black:size={WIDTH}x{HEIGHT}:rate=30,format=gray,geq=lum='min(255,16+floor(T*25))',format=yuv420p");
            var run = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                FfmpegProcess.Quiet(
                    "-y", "-f", "lavfi", "-i", picture, "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
                    "-t", CLIP_SECONDS.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-movflags", "+faststart", "-f", "mp4", source),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(run.Succeeded, run.StderrTail);
            await body(source, directory);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
