using System.Globalization;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Edits far busier than anyone makes by hand, saved for real: hundreds of captions, marks, close-ups, hidden areas,
/// muted stretches, volume changes and speed changes. ffmpeg refuses an expression nested about a hundred deep and a
/// command line longer than Windows starts, and every extra picture input costs it a whole frame of memory; each of
/// these used to fail or run out. The save must succeed, be the edit's length, look as the preview draws it at
/// moments throughout, and be silent where muted.
/// </summary>
/// <remarks>Skipped (passing) without ffmpeg, as every ffmpeg test is.</remarks>
public sealed class BigEditSaveTests
{
    private const int CLIP_SECONDS = 50;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int SAMPLE_RATE = 48_000;
    private const long LENGTH_SLACK_MS = 150;

    /// <summary>The saved frame rate: the clip's own, and the steady rate close-ups and speed changes are saved at.</summary>
    private const int SAVED_FPS = 30;

    /// <summary>A block of the saved picture may differ this much from the preview's, on average per channel: H.264 noise.</summary>
    private const double BLOCK_SLACK = 14;
    private const int BLOCKS = 6;

    private const int MANY_CAPTIONS = 300;
    private const int MANY_MARKS = 150;
    private const int MANY_ZOOMS = 200;
    private const int MANY_HIDDEN = 300;
    private const int MANY_MUTES = 200;
    private const int MANY_SPEEDS = 60;
    private const int MANY_VOLUMES = 120;
    private const int MANY_ANIMATED = 1_100;
    private const int ANIMATED_RUN = 100;

    [Fact]
    public void Expressions_StayShallow_WhateverTheirLength()
    {
        List<string> terms = [.. Enumerable.Range(0, 5_000).Select(index => string.Create(CultureInfo.InvariantCulture, $"between(t,{index},{index + 1})"))];

        Assert.True(Depth(FfmpegExpression.Sum(terms)) < 40);
        Assert.True(Depth(FfmpegExpression.Product(terms)) < 40);
        Assert.Equal("a+b", FfmpegExpression.Sum(["a", "b"]));
        Assert.Equal("0", FfmpegExpression.Sum([]));
        Assert.Equal("1", FfmpegExpression.Product([]));
    }

    [Fact]
    public void OverlayTrack_RunsOfStillItems_AreOneInput_AndAnimatedOnesStayInOrder()
    {
        IReadOnlyList<TimeRange> At(long start, long end) => [new TimeRange(start, end)];
        var layers = OverlayTrack.Plan(
        [
            new OverlayItem(0, At(0, 1_000), Still: true),
            new OverlayItem(1, At(500, 1_500), Still: true),
            new OverlayItem(2, [], Still: true),
            new OverlayItem(3, At(2_000, 3_000), Still: false),
            new OverlayItem(4, At(2_500, 2_600), Still: true),
        ]);

        Assert.Equal(3, layers.Count);
        Assert.Equal([0, 1], layers[0].Items);
        Assert.Equal([new TimeRange(0, 1_500)], layers[0].Shown);
        var states = layers[0].States!;
        Assert.Equal([new TimeRange(0, 500), new TimeRange(500, 1_000), new TimeRange(1_000, 1_500)], states.Select(state => state.Span));
        Assert.Equal([0, 1], states[1].Items);
        Assert.False(layers[1].IsTrack);
        Assert.False(layers[2].IsTrack);

        var list = OverlayTrack.ConcatList(states, (index, _) => $"p{index}.png", "clear.png");
        Assert.Contains("file 'p1.png'\noption framerate 1000\nduration 0.5\n", list, StringComparison.Ordinal);
        Assert.EndsWith("file 'clear.png'\noption framerate 1000\n", list, StringComparison.Ordinal);
    }

    [Fact]
    public void OverlayTrack_ManyAnimatedItems_ShareTracks_ByKind_WhenTheyNeverShowTogether()
    {
        IReadOnlyList<TimeRange> At(long start, long end) => [new TimeRange(start, end)];
        List<OverlayItem> items = [.. Enumerable.Range(0, OverlayTrack.MAX_SEPARATE_ANIMATED + 4)
            .Select(index => new OverlayItem(index, At(index * 100, (index * 100) + 100), Still: false, index < 10 ? LookAnimation.Fade : LookAnimation.Pop))];

        // A still item in the middle of the Pop run, and one Pop item showing over the one before it.
        items.Insert(15, new OverlayItem(100, At(0, 50), Still: true));
        items[^1] = items[^1] with { Shown = At(((OverlayTrack.MAX_SEPARATE_ANIMATED + 2) * 100) + 50, 5_000) };
        var layers = OverlayTrack.Plan(items);

        Assert.Equal(5, layers.Count);
        Assert.True(layers[0].IsAnimatedTrack);
        Assert.Equal(LookAnimation.Fade, layers[0].Animation);
        Assert.Equal(Enumerable.Range(0, 10), layers[0].Items);
        Assert.Equal([new TimeRange(0, 1_000)], layers[0].Shown);
        Assert.Equal(LookAnimation.Pop, layers[1].Animation);
        Assert.Equal(Enumerable.Range(10, 5), layers[1].Items);
        Assert.False(layers[2].IsTrack);
        Assert.Equal([100], layers[2].Items);
        Assert.True(layers[3].IsAnimatedTrack);
        Assert.False(layers[4].IsTrack);

        // Few animated items stay inputs of their own, as they always were.
        Assert.All(OverlayTrack.Plan([.. items.Take(OverlayTrack.MAX_SEPARATE_ANIMATED)]), layer => Assert.False(layer.IsAnimatedTrack));
    }

    [Fact]
    public Task ElevenHundredAnimatedCaptions_SaveAsTheyPreviewAsync() =>
        WithClipAsync(async (source, directory) =>
        {
            // More animated captions than a command line of one input each could hold, a new kind every hundred.
            LookAnimation[] kinds = [LookAnimation.Fade, LookAnimation.SlideUp, LookAnimation.Pop];
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000L);
            var looks = edits.Looks;
            for (var index = 0; index < MANY_ANIMATED; index++)
            {
                var start = 500L + (index * 40);
                looks = looks.WithCaption(new Caption(
                    Guid.NewGuid(),
                    string.Create(CultureInfo.InvariantCulture, $"Word {index}"),
                    CaptionPlacement.Middle,
                    CaptionSize.Large,
                    new TimeRange(start, start + 40),
                    Motion: new LookMotion(kinds[index / ANIMATED_RUN % kinds.Length], LookMotion.DEFAULT_MS)));
            }

            edits = edits.WithLooks(looks);

            var saved = await SaveAsync(source, edits, directory);

            // Coming on (fading, rising, growing) and fully on, in runs of each kind, early and late.
            await AssertLooksAsPreviewedAsync(saved, edits, source, directory, [1_000, 1_033, 6_000, 9_067, 21_033, 43_000]);
        });

    [Fact]
    public Task ThreeHundredCaptions_AndMarks_SaveAsTheyPreviewAsync() =>
        WithClipAsync(async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000L);
            var looks = edits.Looks;
            for (var index = 0; index < MANY_CAPTIONS; index++)
            {
                // A new caption every 120 ms; every tenth one stays on under the next three, at the top.
                var start = 1_000L + (index * 120);
                var top = index % 10 == 0;
                looks = looks.WithCaption(new Caption(
                    Guid.NewGuid(),
                    string.Create(CultureInfo.InvariantCulture, $"Line {index}"),
                    top ? CaptionPlacement.Top : CaptionPlacement.Bottom,
                    CaptionSize.Large,
                    new TimeRange(start, start + (top ? 400 : 100))));
            }

            for (var index = 0; index < MANY_MARKS; index++)
            {
                var start = 1_000L + (index * 240);
                looks = looks.WithMark(new PictureMark(
                    Guid.NewGuid(), MarkShape.Box, new PictureRect(0.1 + (index % 5 * 0.1), 0.3, 0.3, 0.3), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Thick,
                    new TimeRange(start, start + 200)));
            }

            // One animated caption in among them, laid over in its place.
            looks = looks.WithCaption(new Caption(
                Guid.NewGuid(), "Animated", CaptionPlacement.Middle, CaptionSize.Large, new TimeRange(5_000, 8_000), Motion: new LookMotion(LookAnimation.Fade, 400)));
            edits = edits.WithLooks(looks);

            var saved = await SaveAsync(source, edits, directory);

            // On frames clear of every edge: a caption and a mark; two captions and a mark drawn as one picture; the
            // animated caption over them; another caption and mark far along; nothing after the last.
            await AssertLooksAsPreviewedAsync(saved, edits, source, directory, [1_100, 1_300, 6_600, 20_700, 37_500]);
        });

    [Fact]
    public Task TwoHundredCloseUps_SaveAsTheyPreviewAsync() =>
        WithClipAsync(async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000L);
            var looks = edits.Looks;
            for (var index = 0; index < MANY_ZOOMS; index++)
            {
                var start = 500L + (index * 180);
                var area = new PictureRect(0.1 + (index % 4 * 0.1), 0.1 + (index % 3 * 0.1), 0.4, 0.4);
                PictureRect? end = index % 2 == 0 ? area with { X = area.X + 0.1 } : null;
                looks = looks.WithZoom(new PictureZoom(Guid.NewGuid(), area, new TimeRange(start, start + 150), end));
            }

            edits = edits.WithLooks(looks);

            var saved = await SaveAsync(source, edits, directory);

            // Frames inside close-ups easing in and out, near the start, the middle and the end, and one after them all.
            await AssertLooksAsPreviewedAsync(saved, edits, source, directory, [600, 7_800, 18_600, 36_000, 37_000]);
        });

    [Fact]
    public Task ThreeHundredHiddenAreas_SaveAsTheyPreviewAsync() =>
        WithClipAsync(async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000L);
            var looks = edits.Looks;
            for (var index = 0; index < MANY_HIDDEN; index++)
            {
                var start = 500L + (index * 120);
                var style = index % 2 == 0 ? HideStyle.Solid : HideStyle.Blur;
                looks = looks.WithHidden(new HiddenArea(
                    Guid.NewGuid(), new PictureRect(index % 6 * 0.12, 0.2 + (index % 4 * 0.1), 0.25, 0.25), style, new TimeRange(start, start + 100)));
            }

            edits = edits.WithLooks(looks);

            var saved = await SaveAsync(source, edits, directory);

            // A blurred one, a covered one, one far along, and none after them all.
            await AssertLooksAsPreviewedAsync(saved, edits, source, directory, [700, 1_000, 18_100, 36_400]);
        });

    [Fact]
    public Task TwoHundredMutes_ManySpeedsAndVolumes_SaveTheirLength_AndAreSilentWhereMutedAsync() =>
        WithClipAsync(async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000L);
            for (var index = 0; index < MANY_MUTES; index++)
            {
                var start = 500L + (index * 150);
                edits = edits.Mute(start, start + 100);
            }

            for (var index = 0; index < MANY_SPEEDS; index++)
            {
                var start = 31_000L + (index * 250);
                edits = edits.SpeedUp(start, start + 150, index % 3 == 0 ? 0.5 : 2);
            }

            for (var index = 0; index < MANY_VOLUMES; index++)
            {
                var start = 47_000L + (index * 20);
                edits = edits.SetVolume(start, start + 10, 0.8);
            }

            var saved = await SaveAsync(source, edits, directory);

            var samples = await DecodeSoundAsync(saved, directory);
            Assert.InRange(samples.Length * 1_000L / SAMPLE_RATE, edits.ResultDurationMs - LENGTH_SLACK_MS, edits.ResultDurationMs + LENGTH_SLACK_MS);
            var muted = edits.MutedInResult();
            Assert.Equal(MANY_MUTES, muted.Count);
            foreach (var range in new[] { muted[0], muted[MANY_MUTES / 2], muted[^1] })
            {
                Assert.True(Rms(samples, range.StartMs + 25, range.LengthMs - 50) < 0.01, $"Muted at {range} is silent.");
                Assert.True(Rms(samples, range.EndMs + 10, 30) > 0.02, $"The sound plays after {range}.");
            }
        });

    private static async Task<string> SaveAsync(string source, EditDecisionList edits, string directory)
    {
        var saved = Path.Combine(directory, "saved.mp4");
        Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

        var result = await cutter.CutAsync(TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Best), saved, null, CancellationToken.None);

        Assert.True(result.Succeeded, result.Detail);
        Assert.InRange(result.DurationMs, edits.ResultDurationMs - LENGTH_SLACK_MS, edits.ResultDurationMs + LENGTH_SLACK_MS);
        Assert.Equal((WIDTH, HEIGHT), (result.Width, result.Height));
        return saved;
    }

    /// <summary>At each moment of the result, the saved picture is the preview's, block by block.</summary>
    private static async Task AssertLooksAsPreviewedAsync(string saved, EditDecisionList edits, string source, string directory, long[] resultMs)
    {
        using var frames = await Mp4FrameSource.OpenAsync(TestFfmpeg.Path!, source, NullLogSink.Instance, CancellationToken.None);
        SkiaImageCodec codec = new();
        foreach (var atMs in resultMs)
        {
            var savedRgb = await GrabRgbAsync(saved, atMs, directory);
            var sourceMs = edits.ToSourceMs(atMs);
            using var still = codec.Decode(await frames.GetFrameAsync(sourceMs, CancellationToken.None));
            var moment = new PictureMoment(
                edits.Looks, sourceMs, edits.Looks.LevelAt(atMs, edits.ResultDurationMs), ApplyCrop: true, edits.Looks.ZoomWindowAt(atMs, edits),
                Poses: LookPoses.For(edits, atMs), CardLevels: LookPoses.CardLevels(edits, atMs));
            using var preview = PictureLooksPainter.Apply(still, moment);
            var previewRgb = ToRgb(preview);
            for (var by = 0; by < BLOCKS; by++)
            {
                for (var bx = 0; bx < BLOCKS; bx++)
                {
                    var a = BlockMean(previewRgb, bx, by);
                    var b = BlockMean(savedRgb, bx, by);
                    var difference = (Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B)) / 3;
                    Assert.True(difference <= BLOCK_SLACK, string.Create(CultureInfo.InvariantCulture, $"At {atMs} ms block ({bx},{by}): preview {a}, saved {b}."));
                }
            }
        }
    }

    /// <summary>How deeply brackets nest in <paramref name="expression"/>, a function's counted as one.</summary>
    private static int Depth(string expression)
    {
        var (deepest, depth, run) = (0, 0, 0);
        foreach (var character in expression)
        {
            if (character == '(')
            {
                depth++;
                run = 0;
            }
            else if (character == ')')
            {
                depth--;
            }
            else if (character is '+' or '*')
            {
                run++;
            }

            deepest = Math.Max(deepest, depth + run);
        }

        return deepest;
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

    /// <summary>Picks the saved frame of <paramref name="atMs"/> by its number, not by seeking: a close-up easing over a few frames shows a frame early or late.</summary>
    private static string FrameAt(long atMs) => string.Create(CultureInfo.InvariantCulture, $"select=eq(n\\,{Math.Round(atMs * SAVED_FPS / 1_000d)})");

    private static async Task<byte[]> GrabRgbAsync(string path, long atMs, string directory)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".raw");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-i", path, "-vf", FrameAt(atMs), "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        var bytes = await File.ReadAllBytesAsync(raw);
        Assert.Equal(WIDTH * HEIGHT * 3, bytes.Length);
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

    /// <summary>A clip whose brightness rises with time, a different step in each quarter, with a steady tone.</summary>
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
                $"color=c=black:size={WIDTH}x{HEIGHT}:rate={SAVED_FPS},format=gray,geq=lum='min(255,16+floor(T*5)+if(lt(X,{WIDTH / 2}),0,70)+if(lt(Y,{HEIGHT / 2}),0,35))',format=yuv420p");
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
