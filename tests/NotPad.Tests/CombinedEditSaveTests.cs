using System.Globalization;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Every kind of change at once (trims, cuts inside a speed-up, a crop, a hidden area, a mark, text that a cut runs
/// through and text a cut removes, a close-up, fades, muted sound and the sound clean-up), saved for real as an MP4
/// and as a .nxrec. The saved length must be the edit's, and at several moments of the result the saved picture must
/// match what the editor's preview draws there: the preview is the promise of what Save writes.
/// </summary>
/// <remarks>Skipped (passing) without ffmpeg, as every ffmpeg test is; the .nxrec half needs none.</remarks>
public sealed class CombinedEditSaveTests
{
    private const int CLIP_SECONDS = 12;
    private const int CLIP_MS = CLIP_SECONDS * 1_000;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int FRAME_SPACING_MS = 100;
    private const int SAMPLE_RATE = 48_000;

    /// <summary>The saved length may stray this far from the edit's: frame rounding and AAC priming.</summary>
    private const long LENGTH_SLACK_MS = 150;

    /// <summary>A block of the saved picture may differ this much from the preview's, on average per channel: H.264 noise.</summary>
    private const double MP4_BLOCK_SLACK = 12;

    private const double NXREC_BLOCK_SLACK = 6;
    private const int BLOCKS = 6;

    /// <summary>Moments of the result to compare: in the fade-in, the mark, the text, the sped-up parts, the close-up and the fade-out.</summary>
    private static readonly long[] _compareAtMs = [300, 1_200, 2_200, 2_700, 3_600, 4_500, 5_800, 6_900];

    [Fact]
    public void Combined_ResultTimesAddUp_ThroughCutsInsideASpeedUp()
    {
        var edits = Combined();

        // Kept: 0.5–3 s, 4–5 s, 5–6 s at 4x, 6.5–9 s at 4x, 9–11.8 s.
        Assert.Equal(2_500 + 1_000 + 250 + 625 + 2_800, edits.ResultDurationMs);
        Assert.Equal(3_750, edits.ToResultMs(6_500));
        Assert.Null(edits.ToResultMs(6_200));
        Assert.Equal(9_000, edits.ToSourceMs(edits.ToResultMs(9_000)!.Value));

        // The text over the cut shows on over the join; the text past the end never shows.
        Assert.Equal(new TimeRange(1_500, 3_500), edits.LookInResult(edits.Looks.Captions[0].Shown));
        Assert.Null(edits.LookInResult(edits.Looks.Captions[1].Shown));
        Assert.Null(PictureLooks.ZoomTiming(edits.Looks.Zooms[1], edits));
        Assert.Equal([new TimeRange(500, 1_500)], edits.MutedInResult());
    }

    [Fact]
    public Task Combined_Mp4_SavesTheEditsLength_AndMatchesThePreviewAsync() =>
        WithClipAsync(async (source, directory) =>
        {
            var edits = Combined();
            var saved = Path.Combine(directory, "saved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

            var result = await cutter.CutAsync(TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Best), saved, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            Assert.InRange(result.DurationMs, edits.ResultDurationMs - LENGTH_SLACK_MS, edits.ResultDurationMs + LENGTH_SLACK_MS);
            Assert.Equal((240, 240), (result.Width, result.Height));

            using var frames = await Mp4FrameSource.OpenAsync(TestFfmpeg.Path!, source, NullLogSink.Instance, CancellationToken.None);
            SkiaImageCodec codec = new();
            foreach (var atMs in _compareAtMs)
            {
                var savedRgb = await GrabRgbAsync(saved, atMs, 240, 240, directory);
                var sourceMs = edits.ToSourceMs(atMs);
                using var still = codec.Decode(await frames.GetFrameAsync(sourceMs, CancellationToken.None));
                using var preview = PictureLooksPainter.Apply(still, Moment(edits, atMs));
                AssertLooksAlike(preview, savedRgb, MP4_BLOCK_SLACK, atMs);
            }

            var samples = await DecodeSoundAsync(saved, directory);
            Assert.InRange(samples.Length * 1_000L / SAMPLE_RATE, edits.ResultDurationMs - LENGTH_SLACK_MS, edits.ResultDurationMs + LENGTH_SLACK_MS);
            Assert.True(Rms(samples, 700, 600) < 0.01, "The muted stretch is silent.");
            Assert.True(Rms(samples, 1_700, 600) > 0.02, "The sound plays after the muted stretch.");
        });

    [Fact]
    public Task Combined_Mp4_SmallerSize_WithoutSound_ScalesTheCroppedPicture_AndLeavesTheSoundOutAsync() =>
        WithClipAsync(
            async (source, directory) =>
            {
                var edits = Combined();
                var saved = Path.Combine(directory, "small.mp4");
                Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

                var result = await cutter.CutAsync(
                    TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Smaller, SaveSize.Hd720, WithoutSound: true), saved, null, CancellationToken.None);

                Assert.True(result.Succeeded, result.Detail);
                Assert.InRange(result.DurationMs, edits.ResultDurationMs - LENGTH_SLACK_MS, edits.ResultDurationMs + LENGTH_SLACK_MS);
                Assert.Equal((720, 720), (result.Width, result.Height));
                var probe = await Mp4Probe.ProbeAsync(TestFfmpeg.Path!, saved, NullLogSink.Instance, CancellationToken.None);
                Assert.Equal((720, 720, false), (probe.Width, probe.Height, probe.HasAudio));
            },
            1_280,
            960);

    [Fact]
    public void Combined_Nxrec_SavesTheEditsLength_AndMatchesThePreview()
    {
        var edits = Combined();
        using var source = RecordingReader.Open(WriteNxrec());
        MemoryStream destination = new();

        var result = NxrecCutter.Cut(source, edits, destination, null, CancellationToken.None);

        destination.Position = 0;
        using var saved = RecordingReader.Open(destination);
        Assert.Equal(edits.ResultDurationMs, result.DurationMs);
        Assert.Equal((240, 240), (saved.Width, saved.Height));
        SkiaImageCodec codec = new();
        foreach (var atMs in _compareAtMs)
        {
            using var shown = codec.Decode(saved.ReadFramePayload(saved.FindFrameIndexAt((int)atMs)));
            var sourceMs = edits.ToSourceMs(atMs);
            using var still = codec.Decode(source.ReadFramePayload(source.FindFrameIndexAt((int)sourceMs)));
            using var preview = PictureLooksPainter.Apply(still, Moment(edits, atMs));
            AssertLooksAlike(preview, ToRgb(shown), NXREC_BLOCK_SLACK, atMs);
        }
    }

    /// <summary>The whole combined edit, built in the order a person might make it.</summary>
    internal static EditDecisionList Combined()
    {
        var edits = EditDecisionList.Whole(CLIP_MS)
            .Trim(500, 11_800)
            .Cut(3_000, 4_000)
            .SpeedUp(5_000, 9_000, 4)
            .Cut(6_000, 6_500)
            .Mute(1_000, 2_000)
            .Mute(3_200, 3_800)
            .WithSound(new SoundCleanup(ReduceNoise: true, EvenVolume: true));
        // On the timeline (result time): over the cuts and the sped-up parts, and two past the end.
        var looks = edits.Looks
            .WithCrop(new PictureRect(0, 0, 0.75, 1))
            .WithHidden(new HiddenArea(Guid.NewGuid(), new PictureRect(0.5, 0.5, 0.2, 0.2), HideStyle.Solid, new TimeRange(500, 6_375)))
            .WithMark(new PictureMark(
                Guid.NewGuid(), MarkShape.Box, new PictureRect(0.05, 0.55, 0.3, 0.3), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Thick, new TimeRange(500, 2_000)))
            .WithCaption(new Caption(Guid.NewGuid(), "Hello there", CaptionPlacement.Bottom, CaptionSize.Large, new TimeRange(1_500, 3_500)))
            .WithCaption(new Caption(Guid.NewGuid(), "Never seen", CaptionPlacement.Top, CaptionSize.Large, new TimeRange(7_500, 8_000)))
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0.3, 0.3, 0.1, 0.1), new TimeRange(8_000, 9_000)))
            .WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0, 0, 0.25, 0.25), new TimeRange(4_875, 6_875)))
            .WithFades(fadeIn: true, fadeOut: true);
        return edits.WithLooks(looks);
    }

    /// <summary>What the editor's preview draws at <paramref name="resultMs"/> when nothing is selected.</summary>
    private static PictureMoment Moment(EditDecisionList edits, long resultMs)
    {
        return new PictureMoment(
            edits.Looks, resultMs, edits.Looks.LevelAt(resultMs, edits.ResultDurationMs), ApplyCrop: true, edits.Looks.ZoomWindowAt(resultMs, edits));
    }

    /// <summary>The two pictures split into blocks: each block's average colour must be close, so a look in the wrong place fails.</summary>
    private static void AssertLooksAlike(DecodedImage preview, byte[] savedRgb, double slack, long atMs)
    {
        Assert.Equal(240, preview.Width);
        Assert.Equal(240, preview.Height);
        var previewRgb = ToRgb(preview);
        for (var by = 0; by < BLOCKS; by++)
        {
            for (var bx = 0; bx < BLOCKS; bx++)
            {
                var a = BlockMean(previewRgb, 240, 240, bx, by);
                var b = BlockMean(savedRgb, 240, 240, bx, by);
                var difference = Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B);
                Assert.True(
                    difference / 3 <= slack,
                    string.Create(CultureInfo.InvariantCulture, $"At {atMs} ms block ({bx},{by}): preview {a}, saved {b}."));
            }
        }
    }

    private static (double R, double G, double B) BlockMean(byte[] rgb, int width, int height, int bx, int by)
    {
        var (x0, y0) = (bx * width / BLOCKS, by * height / BLOCKS);
        var (x1, y1) = ((bx + 1) * width / BLOCKS, (by + 1) * height / BLOCKS);
        double r = 0, g = 0, b = 0;
        var count = 0;
        for (var y = y0; y < y1; y++)
        {
            for (var x = x0; x < x1; x++)
            {
                var at = ((y * width) + x) * 3;
                r += rgb[at];
                g += rgb[at + 1];
                b += rgb[at + 2];
                count++;
            }
        }

        return (Math.Round(r / count), Math.Round(g / count), Math.Round(b / count));
    }

    private static byte[] ToRgb(DecodedImage image)
    {
        var rgb = new byte[image.Width * image.Height * 3];
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var from = (y * image.Stride) + (x * 4);
                var to = ((y * image.Width) + x) * 3;
                rgb[to] = image.Bgra[from + 2];
                rgb[to + 1] = image.Bgra[from + 1];
                rgb[to + 2] = image.Bgra[from];
            }
        }

        return rgb;
    }

    /// <summary>Brightness that rises with time, a different step in each quarter: a block's colour says when and where.</summary>
    private static byte LumaAt(long ms, int x, int y) =>
        (byte)Math.Min(255, 16 + (ms / 100) + (x < WIDTH / 2 ? 0 : 70) + (y < HEIGHT / 2 ? 0 : 35));

    /// <summary>A .nxrec of the same picture as the MP4 clip, a frame every 100 ms.</summary>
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
                        var luma = LumaAt(ms, x, y);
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

    private static async Task<byte[]> GrabRgbAsync(string path, long atMs, int width, int height, string directory)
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
        Assert.Equal(width * height * 3, bytes.Length);
        return bytes;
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

    private static async Task WithClipAsync(Func<string, string, Task> body, int width = WIDTH, int height = HEIGHT)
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
                $"color=c=black:size={width}x{height}:rate=30,format=gray,geq=lum='min(255,16+floor(T*10)+if(lt(X,{width / 2}),0,70)+if(lt(Y,{height / 2}),0,35))',format=yuv420p");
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
