using System.Globalization;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// A caption on the timeline over a clip at 2x and on over a clip moved before it, saved for real as an MP4 and as a
/// .nxrec: at moments either side of each of its ends and inside each clip under it, the saved picture must show the
/// caption exactly when the timeline has it, and match what the preview draws there.
/// </summary>
/// <remarks>Skipped (passing) without ffmpeg, as every ffmpeg test is; the .nxrec half needs none.</remarks>
public sealed class TimelineLooksSaveTests
{
    private const int CLIP_SECONDS = 10;
    private const int CLIP_MS = CLIP_SECONDS * 1_000;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int FRAME_SPACING_MS = 100;
    private const int BLOCKS = 6;
    private const int SAMPLE_RATE = 48_000;

    /// <summary>How far a caption runs past the video's end.</summary>
    private const int TAIL_MS = 2_000;

    /// <summary>The saved length may stray this far from the edit's: frame rounding and AAC priming.</summary>
    private const long LENGTH_SLACK_MS = 150;

    /// <summary>How far a block of the saved picture may stray from the preview's, on average per channel: H.264 noise.</summary>
    private const double MP4_SLACK = 12;

    private const double NXREC_SLACK = 6;

    /// <summary>How far the caption's own block of the picture is from the same block without it, at the least.</summary>
    private const double CAPTION_CHANGES_A_BLOCK = 30;

    /// <summary>How far the caption's block is from black alone: its white words on a dark box over black.</summary>
    private const double CAPTION_ON_BLACK_CHANGES_A_BLOCK = 15;

    /// <summary>The caption: on the timeline from 0.5 s to 2.5 s, over the 2x clip (0–1 s) and on over the moved one.</summary>
    private static readonly TimeRange _captionShown = new(500, 2_500);

    /// <summary>Moments to look at, and whether the caption shows there: before it, in the 2x clip, after the join, after it.</summary>
    private static readonly (long AtMs, bool Shows)[] _moments =
        [(250, false), (750, true), (1_500, true), (2_300, true), (2_750, false), (5_000, false)];

    [Fact]
    public void Edit_PutsTheCaptionOverA2xClipAndAMovedOne()
    {
        var edits = Edit();

        // 3–5 s at 2x plays at 0–1 s, 5–10 s (moved) at 1–6 s, 0–3 s at 6–9 s.
        Assert.Equal(9_000, edits.ResultDurationMs);
        Assert.Equal(3_000, edits.ToSourceMs(0));
        Assert.Equal(5_000, edits.ToSourceMs(1_000));
        Assert.Equal(0, edits.ToSourceMs(6_000));
        Assert.Equal(_captionShown, edits.TextInResult(edits.Looks.Captions[0].Shown));
        foreach (var (atMs, shows) in _moments)
        {
            Assert.Equal(shows, edits.Looks.CaptionsAt(atMs).Any());
        }
    }

    [Fact]
    public Task Mp4_ShowsTheCaptionAtItsTimelineMoments_AsThePreviewDoesAsync() => WithClipAsync(async (source, directory) =>
    {
        var edits = Edit();
        var saved = Path.Combine(directory, "saved.mp4");
        Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

        var result = await cutter.CutAsync(TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Best), saved, null, CancellationToken.None);

        Assert.True(result.Succeeded, result.Detail);
        using var frames = await Mp4FrameSource.OpenAsync(TestFfmpeg.Path!, source, NullLogSink.Instance, CancellationToken.None);
        SkiaImageCodec codec = new();
        foreach (var (atMs, shows) in _moments)
        {
            var savedRgb = await GrabRgbAsync(saved, atMs, directory);
            var sourceMs = edits.ToSourceMs(atMs);
            var still = await frames.GetFrameAsync(sourceMs, CancellationToken.None);
            AssertShowsAsPreviewed(codec, still, edits, atMs, shows, savedRgb, MP4_SLACK);
        }
    });

    [Fact]
    public void Nxrec_ShowsTheCaptionAtItsTimelineMoments_AsThePreviewDoes()
    {
        var edits = Edit();
        using var source = RecordingReader.Open(WriteNxrec());
        MemoryStream destination = new();

        var result = NxrecCutter.Cut(source, edits, destination, null, CancellationToken.None);

        Assert.Equal(edits.ResultDurationMs, result.DurationMs);
        destination.Position = 0;
        using var saved = RecordingReader.Open(destination);
        SkiaImageCodec codec = new();
        foreach (var (atMs, shows) in _moments)
        {
            using var shown = codec.Decode(saved.ReadFramePayload(saved.FindFrameIndexAt((int)atMs)));
            var sourceMs = edits.ToSourceMs(atMs);
            var still = source.ReadFramePayload(source.FindFrameIndexAt((int)sourceMs));
            AssertShowsAsPreviewed(codec, still, edits, atMs, shows, ToRgb(shown), NXREC_SLACK);
        }
    }

    [Fact]
    public Task Mp4_ACaptionTwoSecondsPastTheEnd_MakesItTwoSecondsLonger_BlackAndSilentUnderItAsync() => WithClipAsync(async (source, directory) =>
    {
        var edits = PastTheEnd();
        var saved = Path.Combine(directory, "longer.mp4");
        Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

        var result = await cutter.CutAsync(TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Best), saved, null, CancellationToken.None);

        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal(CLIP_MS + TAIL_MS, edits.ResultDurationMs);
        Assert.InRange(result.DurationMs, edits.ResultDurationMs - LENGTH_SLACK_MS, edits.ResultDurationMs + LENGTH_SLACK_MS);
        var probe = await Mp4Probe.ProbeAsync(TestFfmpeg.Path!, saved, NullLogSink.Instance, CancellationToken.None);
        Assert.InRange(probe.DurationMs!.Value, edits.ResultDurationMs - LENGTH_SLACK_MS, edits.ResultDurationMs + LENGTH_SLACK_MS);

        // Over the video the caption is on the picture; past its end, on black, as the preview draws it there.
        using var frames = await Mp4FrameSource.OpenAsync(TestFfmpeg.Path!, source, NullLogSink.Instance, CancellationToken.None);
        SkiaImageCodec codec = new();
        AssertShowsAsPreviewed(codec, await frames.GetFrameAsync(9_000, CancellationToken.None), edits, 9_000, true, await GrabRgbAsync(saved, 9_000, directory), MP4_SLACK);
        foreach (var atMs in new long[] { 10_500, 11_500 })
        {
            AssertBlackWithTheCaption(edits, atMs, await GrabRgbAsync(saved, atMs, directory), MP4_SLACK);
        }

        // The sound plays to the video's end, then is silent under the caption.
        var samples = await DecodeSoundAsync(saved, directory);
        Assert.InRange(samples.Length * 1_000L / SAMPLE_RATE, edits.ResultDurationMs - LENGTH_SLACK_MS, edits.ResultDurationMs + LENGTH_SLACK_MS);
        Assert.True(Rms(samples, 9_000, 800) > 0.02, "The sound plays over the video.");
        Assert.True(Rms(samples, 10_300, 1_400) < 0.001, "The sound is silent past the video's end.");
    });

    [Fact]
    public void Nxrec_ACaptionTwoSecondsPastTheEnd_MakesItTwoSecondsLonger_BlackUnderIt()
    {
        var edits = PastTheEnd();
        using var source = RecordingReader.Open(WriteNxrec());
        MemoryStream destination = new();

        var result = NxrecCutter.Cut(source, edits, destination, null, CancellationToken.None);

        Assert.Equal(CLIP_MS + TAIL_MS, result.DurationMs);
        destination.Position = 0;
        using var saved = RecordingReader.Open(destination);
        Assert.Equal(CLIP_MS + TAIL_MS, saved.DurationMs);
        SkiaImageCodec codec = new();
        foreach (var atMs in new long[] { 10_000, 10_500, 11_900 })
        {
            using var shown = codec.Decode(saved.ReadFramePayload(saved.FindFrameIndexAt((int)atMs)));
            AssertBlackWithTheCaption(edits, atMs, ToRgb(shown), NXREC_SLACK);
        }
    }

    [Fact]
    public void Nxrec_AnimatesCaptionsAndFadesCardBackgrounds_AsThePreviewDoes()
    {
        // A caption sliding up in and away over 1–3 s, and a card over 4–6 s whose background fades in and out.
        var edits = EditDecisionList.Whole(CLIP_MS);
        edits = edits.WithLooks(edits.Looks
            .WithCaption(new Caption(
                Guid.NewGuid(), "SLIDING TEXT", CaptionPlacement.Middle, CaptionSize.Large, new TimeRange(1_000, 3_000), new LookMotion(LookAnimation.SlideUp, 600)))
            .WithCaption(new Caption(Guid.NewGuid(), "CARD", CaptionPlacement.Middle, CaptionSize.Large, new TimeRange(4_000, 6_000), Card: CaptionCard.Solid)));
        using var source = RecordingReader.Open(WriteNxrec());
        MemoryStream destination = new();

        NxrecCutter.Cut(source, edits, destination, null, CancellationToken.None);

        destination.Position = 0;
        using var saved = RecordingReader.Open(destination);
        SkiaImageCodec codec = new();
        Dictionary<long, byte[]> savedAt = [];
        Dictionary<long, byte[]> previewAt = [];

        // Coming on, held, going off: for the caption, then for the card's background.
        foreach (var atMs in new long[] { 1_150, 1_400, 2_000, 2_600, 2_850, 4_200, 5_000, 5_800 })
        {
            var index = saved.FindFrameIndexAt((int)atMs);
            var frameMs = saved.Frames[index].TimestampMs;
            Assert.InRange(atMs - frameMs, 0, NxrecCutter.FADE_STEP_MS);
            using var shown = codec.Decode(saved.ReadFramePayload(index));
            var still = source.ReadFramePayload(source.FindFrameIndexAt(frameMs));
            using var preview = PictureLooksPainter.Apply(codec.Decode(still), Moment(edits, frameMs));
            savedAt[atMs] = ToRgb(shown);
            previewAt[atMs] = ToRgb(preview);
            var worst = WorstBlock(previewAt[atMs], savedAt[atMs]);
            Assert.True(worst <= NXREC_SLACK, string.Create(CultureInfo.InvariantCulture, $"At {atMs} ms (frame {frameMs}): worst block {worst:0.0}."));
        }

        // Plainly animated, not drawn still: part-way on differs from held as much as it does in the preview.
        // Measured against the preview, not a fixed amount, so a machine with other fonts draws a fair test.
        AssertChangesAsThePreviewDoes(savedAt, previewAt, 1_150, 2_000);
        AssertChangesAsThePreviewDoes(savedAt, previewAt, 4_200, 5_000);
    }

    /// <summary>
    /// Parts 0–3 s, 3–5 s at 2x and 5–10 s; the 2x part moved first and 5–10 s after it, then a caption added on the
    /// timeline at 0.5–2.5 s, after the clips were arranged, as a person would.
    /// </summary>
    private static EditDecisionList Edit()
    {
        var edits = EditDecisionList.Whole(CLIP_MS).Split(3_000).Split(5_000).SpeedUp(3_000, 5_000, 2);
        edits = edits.MovePart(new TimeRange(3_000, 5_000), 0).MovePart(new TimeRange(5_000, CLIP_MS), 1);
        return edits.WithLooks(edits.Looks.WithCaption(new Caption(
            Guid.NewGuid(), "TIMELINE TEXT", CaptionPlacement.Middle, CaptionSize.Large, _captionShown)));
    }

    /// <summary>
    /// The saved picture at <paramref name="atMs"/> matches, block for block, the preview with the caption when it
    /// <paramref name="shows"/> there and the preview without it when not; and the two previews differ plainly, so a
    /// caption at the wrong moment cannot pass.
    /// </summary>
    private static void AssertShowsAsPreviewed(IImageCodec codec, byte[] still, EditDecisionList edits, long atMs, bool shows, byte[] savedRgb, double slack)
    {
        using var withCaption = PictureLooksPainter.Apply(codec.Decode(still), Moment(edits, atMs));
        using var withoutCaption = PictureLooksPainter.Apply(codec.Decode(still), Moment(edits.WithLooks(PictureLooks.None), atMs));
        var (withRgb, withoutRgb) = (ToRgb(withCaption), ToRgb(withoutCaption));
        var toWith = WorstBlock(withRgb, savedRgb);
        var toWithout = WorstBlock(withoutRgb, savedRgb);

        var context = string.Create(CultureInfo.InvariantCulture, $"At {atMs} ms: worst block from the caption {toWith:0.0}, from none {toWithout:0.0}.");
        Assert.True(WorstBlock(withRgb, withoutRgb) >= CAPTION_CHANGES_A_BLOCK || !edits.Looks.CaptionsAt(atMs).Any(), context);
        Assert.True((shows ? toWith : toWithout) <= slack, context);
    }

    /// <summary>The whole clip, and a caption from 8 s to 2 s past its end.</summary>
    private static EditDecisionList PastTheEnd()
    {
        var edits = EditDecisionList.Whole(CLIP_MS);
        return edits.WithLooks(edits.Looks.WithCaption(new Caption(
            Guid.NewGuid(), "PAST THE END", CaptionPlacement.Middle, CaptionSize.Large, new TimeRange(8_000, CLIP_MS + TAIL_MS))));
    }

    /// <summary>
    /// The saved picture at <paramref name="atMs"/> is the preview's past the video's end: black with the caption drawn
    /// on it, plainly not black alone.
    /// </summary>
    private static void AssertBlackWithTheCaption(EditDecisionList edits, long atMs, byte[] savedRgb, double slack)
    {
        using var black = Black();
        using var preview = PictureLooksPainter.Apply(Black(), Moment(edits, atMs));
        var previewRgb = ToRgb(preview);
        var fromBlack = WorstBlock(ToRgb(black), savedRgb);
        var context = string.Create(CultureInfo.InvariantCulture, $"At {atMs} ms: worst block from black alone {fromBlack:0.0}.");
        Assert.True(WorstBlock(previewRgb, savedRgb) <= slack, context);
        Assert.True(fromBlack >= CAPTION_ON_BLACK_CHANGES_A_BLOCK, context);
        Assert.True(BlockMean(savedRgb, 0, 0).R < slack, context);
    }

    /// <summary>A black picture, as the preview shows past the video's end.</summary>
    private static DecodedImage Black()
    {
        var length = WIDTH * HEIGHT * 4;
        var bgra = DecodedImage.RentBuffer(length);
        Array.Clear(bgra, 0, length);
        for (var alpha = 3; alpha < length; alpha += 4)
        {
            bgra[alpha] = 255;
        }

        return new DecodedImage(WIDTH, HEIGHT, WIDTH * 4, bgra, length);
    }

    private static async Task<float[]> DecodeSoundAsync(string path, string directory)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pcm");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-i", path, "-vn", "-ac", "1", "-ar", SAMPLE_RATE.ToString(CultureInfo.InvariantCulture), "-f", "f32le", raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        var bytes = await File.ReadAllBytesAsync(raw);
        var samples = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * sizeof(float));
        return samples;
    }

    private static double Rms(float[] samples, long startMs, long lengthMs)
    {
        var first = (int)Math.Clamp(startMs * SAMPLE_RATE / 1_000, 0, samples.Length);
        var count = (int)Math.Clamp(lengthMs * SAMPLE_RATE / 1_000, 0, samples.Length - first);
        return count == 0 ? 0 : Math.Sqrt(samples.Skip(first).Take(count).Average(sample => (double)sample * sample));
    }

    /// <summary>What the preview draws at <paramref name="resultMs"/> when nothing is selected.</summary>
    private static PictureMoment Moment(EditDecisionList edits, long resultMs) => new(
        edits.Looks,
        resultMs,
        edits.Looks.LevelAt(resultMs, edits.ResultDurationMs),
        ApplyCrop: true,
        edits.Looks.ZoomWindowAt(resultMs, edits),
        LookPoses.For(edits, resultMs),
        LookPoses.CardLevels(edits, resultMs));

    /// <summary>The largest difference per channel between the two pictures' blocks' average colours.</summary>
    private static double WorstBlock(byte[] a, byte[] b)
    {
        var worst = 0d;
        for (var by = 0; by < BLOCKS; by++)
        {
            for (var bx = 0; bx < BLOCKS; bx++)
            {
                var one = BlockMean(a, bx, by);
                var other = BlockMean(b, bx, by);
                worst = Math.Max(worst, (Math.Abs(one.R - other.R) + Math.Abs(one.G - other.G) + Math.Abs(one.B - other.B)) / 3);
            }
        }

        return worst;
    }

    private static (double R, double G, double B) BlockMean(byte[] rgb, int bx, int by)
    {
        var (x0, y0) = (bx * WIDTH / BLOCKS, by * HEIGHT / BLOCKS);
        var (x1, y1) = ((bx + 1) * WIDTH / BLOCKS, (by + 1) * HEIGHT / BLOCKS);
        double r = 0, g = 0, b = 0;
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var at = ((y * WIDTH) + x) * 3;
                r += rgb[at];
                g += rgb[at + 1];
                b += rgb[at + 2];
                count++;
            }
        }

        return (r / count, g / count, b / count);
    }

    private static byte[] ToRgb(DecodedImage image)
    {
        Assert.Equal((WIDTH, HEIGHT), (image.Width, image.Height));
        var rgb = new byte[WIDTH * HEIGHT * 3];
        for (var y = 0; y < HEIGHT; y++)
        {
            for (var x = 0; x < WIDTH; x++)
            {
                var from = (y * image.Stride) + (x * 4);
                var to = ((y * WIDTH) + x) * 3;
                rgb[to] = image.Bgra[from + 2];
                rgb[to + 1] = image.Bgra[from + 1];
                rgb[to + 2] = image.Bgra[from];
            }
        }

        return rgb;
    }

    /// <summary>Bright, and brighter with time, a different step in each half: a block's colour says when and where.</summary>
    private static byte LumaAt(long ms, int x) => (byte)Math.Min(255, 120 + (ms / 100) + (x < WIDTH / 2 ? 0 : 30));

    /// <summary>A .nxrec of the same picture as the MP4 clip, a frame every 100 ms.</summary>
    private static void AssertChangesAsThePreviewDoes(Dictionary<long, byte[]> savedAt, Dictionary<long, byte[]> previewAt, long partWayMs, long heldMs)
    {
        var previewChange = WorstBlock(previewAt[partWayMs], previewAt[heldMs]);
        var savedChange = WorstBlock(savedAt[partWayMs], savedAt[heldMs]);
        var context = string.Create(CultureInfo.InvariantCulture, $"{partWayMs} vs {heldMs} ms: preview changes {previewChange:0.0}, save changes {savedChange:0.0}.");
        Assert.True(previewChange > 2 * NXREC_SLACK, context);
        Assert.True(savedChange >= previewChange - (2 * NXREC_SLACK), context);
    }

    private static MemoryStream WriteNxrec()
    {
        SkiaImageCodec codec = new();
        MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, WIDTH, HEIGHT, RecordingCodec.Png, DateTime.UtcNow, leaveOpen: true))
        {
            var bgra = new byte[WIDTH * HEIGHT * 4];
            for (var ms = 0; ms < CLIP_MS; ms += FRAME_SPACING_MS)
            {
                for (var y = 0; y < HEIGHT; y++)
                {
                    for (var x = 0; x < WIDTH; x++)
                    {
                        var at = ((y * WIDTH) + x) * 4;
                        var luma = LumaAt(ms, x);
                        (bgra[at], bgra[at + 1], bgra[at + 2], bgra[at + 3]) = (luma, luma, luma, 255);
                    }
                }

                writer.WriteFrame(ms, codec.EncodePng(bgra, WIDTH, HEIGHT, WIDTH * 4, 0));
            }

            writer.Complete(CLIP_MS);
        }

        stream.Position = 0;
        return stream;
    }

    private static async Task<byte[]> GrabRgbAsync(string path, long atMs, string directory)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".raw");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-ss", FfmpegProcess.Seconds(atMs), "-i", path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        var bytes = await File.ReadAllBytesAsync(raw);
        Assert.Equal(WIDTH * HEIGHT * 3, bytes.Length);
        return bytes;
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
                $"color=c=black:size={WIDTH}x{HEIGHT}:rate=30,format=gray,geq=lum='min(255,120+floor(T*10)+if(lt(X,{WIDTH / 2}),0,30))',format=yuv420p");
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
