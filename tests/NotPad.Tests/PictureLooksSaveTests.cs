using System.Globalization;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Real MP4 saves with the picture changed: the saved frames are decoded and their pixels checked, so a blur that
/// does not blur, a crop of the wrong part or a caption at the wrong time fails here rather than in someone's video.
/// </summary>
/// <remarks>Skipped (passing) without ffmpeg, as every ffmpeg test is.</remarks>
public sealed class PictureLooksSaveTests
{
    private const int CLIP_SECONDS = 4;
    private const int CLIP_MS = CLIP_SECONDS * 1_000;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int SAMPLE_RATE = 48_000;

    /// <summary>The flat clip's colour, as grey: a caption's white words and dark box both stand out on it.</summary>
    private const int FLAT_LUMA_MIN = 60;
    private const int FLAT_LUMA_MAX = 160;

    private static readonly PictureRect _box = new(0.25, 0.25, 0.5, 0.5);

    [Fact]
    public Task Blur_SmoothsTheBox_OnlyWhileItShows_AndLeavesTheRestAsync() =>
        WithClipAsync(Noise, withAudio: false, async (source, directory) =>
        {
            var edits = WithLooks(looks => looks.WithHidden(new HiddenArea(Guid.NewGuid(), _box, HideStyle.Blur, new TimeRange(1_000, 3_000))));

            var saved = await SaveAsync(source, edits, directory);

            var (x, y, width, height) = _box.ToPixels(WIDTH, HEIGHT, even: true);
            var inside = (x + 8, y + 8, width - 16, height - 16);
            var outside = (0, 0, 60, 40);
            var blurred = await GrabAsync(saved, 2_000, directory);
            Assert.True(Detail(blurred, WIDTH, inside) < Detail(blurred, WIDTH, outside) * 0.2,
                $"Detail in the box {Detail(blurred, WIDTH, inside)}, beside it {Detail(blurred, WIDTH, outside)}.");

            var before = await GrabAsync(saved, 500, directory);
            Assert.True(Detail(before, WIDTH, inside) > Detail(before, WIDTH, outside) * 0.6,
                $"Before it shows: detail in the box {Detail(before, WIDTH, inside)}, beside it {Detail(before, WIDTH, outside)}.");
        });

    [Fact]
    public Task Solid_CoversTheBoxInBlackAsync() =>
        WithClipAsync(Pattern, withAudio: false, async (source, directory) =>
        {
            var edits = WithLooks(looks => looks.WithHidden(new HiddenArea(Guid.NewGuid(), _box, HideStyle.Solid, new TimeRange(0, CLIP_MS))));

            var saved = await SaveAsync(source, edits, directory);

            var frame = await GrabAsync(saved, 1_500, directory);
            var (x, y, width, height) = _box.ToPixels(WIDTH, HEIGHT, even: true);
            Assert.True(Mean(frame, WIDTH, (x + 4, y + 4, width - 8, height - 8)) < 24, "The box is black.");
            Assert.True(Mean(frame, WIDTH, (WIDTH - 40, HEIGHT / 2, 30, 30)) > 24, "Beside it is not.");
        });

    [Fact]
    public Task Crop_WritesTheCroppedSize_FromThatPartOfThePictureAsync() =>
        WithClipAsync(Pattern, withAudio: false, async (source, directory) =>
        {
            var crop = new PictureRect(0.5, 0, 0.5, 0.5);
            var edits = WithLooks(looks => looks.WithCrop(crop));

            var (saved, result) = await SaveWithResultAsync(source, edits, directory);

            Assert.Equal((WIDTH / 2, HEIGHT / 2), (result.Width, result.Height));
            var probe = await Mp4Probe.ProbeAsync(TestFfmpeg.Path!, saved, NullLogSink.Instance, CancellationToken.None);
            Assert.Equal((WIDTH / 2, HEIGHT / 2), (probe.Width, probe.Height));

            var original = await GrabAsync(source, 1_000, directory);
            var cropped = await GrabAsync(saved, 1_000, directory, WIDTH / 2, HEIGHT / 2);
            double difference = 0;
            for (var row = 0; row < HEIGHT / 2; row++)
            {
                for (var column = 0; column < WIDTH / 2; column++)
                {
                    difference += Math.Abs(cropped[(row * (WIDTH / 2)) + column] - original[(row * WIDTH) + (WIDTH / 2) + column]);
                }
            }

            var average = difference / (WIDTH / 2 * (HEIGHT / 2));
            Assert.True(average < 12, $"The cropped picture differs from that part of the original by {average} a pixel.");
        });

    [Fact]
    public Task Caption_ShowsWhiteWordsOnADarkBox_OnlyOverItsTimeAsync() =>
        WithClipAsync(Flat, withAudio: false, async (source, directory) =>
        {
            var caption = new Caption(Guid.NewGuid(), "Hello there", CaptionPlacement.Bottom, CaptionSize.Large, new TimeRange(1_000, 2_000));
            var edits = WithLooks(looks => looks.WithCaption(caption));

            var saved = await SaveAsync(source, edits, directory);

            var shown = await GrabAsync(saved, 1_500, directory);
            var hidden = await GrabAsync(saved, 2_500, directory);
            var band = (0, HEIGHT * 2 / 3, WIDTH, HEIGHT / 3);
            Assert.True(Count(shown, WIDTH, band, luma => luma > 220) > 40, "White words in the bottom third while it shows.");
            Assert.True(Count(shown, WIDTH, band, luma => luma < 40) > 200, "A dark box behind them.");
            Assert.Equal(0, Count(hidden, WIDTH, band, luma => luma > 220 || luma < 40));
            Assert.Equal(0, Count(shown, WIDTH, (0, 0, WIDTH, HEIGHT / 2), luma => luma > 220 || luma < 40));
        });

    [Fact]
    public Task Fades_FromAndToBlack_PictureAndSoundAsync() =>
        WithClipAsync(Flat, withAudio: true, async (source, directory) =>
        {
            var edits = WithLooks(looks => looks.WithFades(fadeIn: true, fadeOut: true));

            var saved = await SaveAsync(source, edits, directory);

            var whole = (0, 0, WIDTH, HEIGHT);
            Assert.True(Mean(await GrabAsync(saved, 0, directory), WIDTH, whole) < 30, "It opens on black.");
            var middle = Mean(await GrabAsync(saved, 2_000, directory), WIDTH, whole);
            Assert.InRange(middle, FLAT_LUMA_MIN, FLAT_LUMA_MAX);
            Assert.True(Mean(await GrabAsync(saved, CLIP_MS - 60, directory), WIDTH, whole) < middle * 0.25, "It closes on black.");

            var samples = await DecodeSoundAsync(saved, directory);
            Assert.True(Rms(samples, 0, 50) < Rms(samples, 2_000, 200) * 0.2, "The sound fades in.");
            Assert.True(Rms(samples, CLIP_MS - 80, 50) < Rms(samples, 2_000, 200) * 0.2, "The sound fades out.");
            Assert.True(Rms(samples, 2_000, 200) > 0.05, "The sound plays in the middle.");
        });

    [Fact]
    public Task Everything_AtOnce_WithACut_SavesAsync() =>
        WithClipAsync(Pattern, withAudio: true, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_MS).Cut(1_000, 1_500);
            edits = edits.WithLooks(edits.Looks
                .WithHidden(new HiddenArea(Guid.NewGuid(), _box, HideStyle.Blur, new TimeRange(0, CLIP_MS)))
                .WithHidden(new HiddenArea(Guid.NewGuid(), new PictureRect(0, 0, 0.2, 0.2), HideStyle.Solid, new TimeRange(500, 2_000)))
                .WithCrop(new PictureRect(0.1, 0.1, 0.8, 0.8))
                .WithCaption(new Caption(Guid.NewGuid(), "It's 100% \"done\": [ok]; a=b, c\\d", CaptionPlacement.Top, CaptionSize.Small, new TimeRange(0, edits.ResultDurationMs)))
                .WithCaption(new Caption(Guid.NewGuid(), "Two", CaptionPlacement.Middle, CaptionSize.Medium, new TimeRange(2_000, 3_000)))
                .WithFades(fadeIn: true, fadeOut: true));

            var (_, result) = await SaveWithResultAsync(source, edits, directory);

            Assert.Equal(256, result.Width);
            Assert.Equal(192, result.Height);
            Assert.InRange(result.DurationMs, CLIP_MS - 500 - 200, CLIP_MS - 500 + 200);
        });

    private static EditDecisionList WithLooks(Func<PictureLooks, PictureLooks> change)
    {
        var edits = EditDecisionList.Whole(CLIP_MS);
        return edits.WithLooks(change(edits.Looks));
    }

    private static async Task<string> SaveAsync(string source, EditDecisionList edits, string directory) =>
        (await SaveWithResultAsync(source, edits, directory)).Path;

    private static async Task<(string Path, Mp4CutResult Result)> SaveWithResultAsync(string source, EditDecisionList edits, string directory)
    {
        var destination = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".mp4");
        Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);
        // Best is libx264 on every machine: a hardware encoder's bitrate turns the noise clip to mush, blurred or not.
        var result = await cutter.CutAsync(TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Best), destination, null, CancellationToken.None);
        Assert.True(result.Succeeded, result.Detail);
        return (destination, result);
    }

    /// <summary>The frame at <paramref name="atMs"/> as one byte of brightness per pixel.</summary>
    private static async Task<byte[]> GrabAsync(string path, long atMs, string directory, int width = WIDTH, int height = HEIGHT)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".gray");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-ss", FfmpegProcess.Seconds(atMs), "-i", path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        var bytes = await File.ReadAllBytesAsync(raw);
        Assert.Equal(width * height, bytes.Length);
        return bytes;
    }

    private static async Task<float[]> DecodeSoundAsync(string path, string directory)
    {
        var raw = Path.Combine(directory, "sound.raw");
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

    /// <summary>How much neighbouring pixels differ, squared, on average, in a box: fine detail, which a blur takes away.</summary>
    private static double Detail(byte[] luma, int stride, (int X, int Y, int Width, int Height) box)
    {
        double total = 0;
        var count = 0;
        for (var y = box.Y; y < box.Y + box.Height; y++)
        {
            for (var x = box.X; x < box.X + box.Width - 1; x++)
            {
                var step = luma[(y * stride) + x] - luma[(y * stride) + x + 1];
                total += step * step;
                count++;
            }
        }

        return total / Math.Max(1, count);
    }

    private static double Mean(byte[] luma, int stride, (int X, int Y, int Width, int Height) box)
    {
        double total = 0;
        for (var y = box.Y; y < box.Y + box.Height; y++)
        {
            for (var x = box.X; x < box.X + box.Width; x++)
            {
                total += luma[(y * stride) + x];
            }
        }

        return total / Math.Max(1, box.Width * box.Height);
    }

    private static int Count(byte[] luma, int stride, (int X, int Y, int Width, int Height) box, Func<byte, bool> test)
    {
        var count = 0;
        for (var y = box.Y; y < box.Y + box.Height; y++)
        {
            for (var x = box.X; x < box.X + box.Width; x++)
            {
                if (test(luma[(y * stride) + x]))
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>A busy test pattern: plenty of fine detail for a blur to take away.</summary>
    private static string Pattern => string.Create(CultureInfo.InvariantCulture, $"testsrc2=size={WIDTH}x{HEIGHT}:rate=30");

    /// <summary>Grey noise, different in every pixel and frame: all fine detail, which a blur takes away.</summary>
    private static string Noise => string.Create(CultureInfo.InvariantCulture, $"color=c=0x808080:size={WIDTH}x{HEIGHT}:rate=30,noise=alls=80:allf=t+u");

    /// <summary>One flat mid colour: anything drawn on it stands out.</summary>
    private static string Flat => string.Create(CultureInfo.InvariantCulture, $"color=c=0x406890:size={WIDTH}x{HEIGHT}:rate=30");

    private static async Task WithClipAsync(string picture, bool withAudio, Func<string, string, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "rec.mp4");
            List<string> arguments = ["-y", "-f", "lavfi", "-i", picture];
            if (withAudio)
            {
                arguments.AddRange(["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000"]);
            }

            arguments.AddRange(["-t", CLIP_SECONDS.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p"]);
            if (withAudio)
            {
                arguments.AddRange(["-c:a", "aac"]);
            }

            arguments.AddRange(["-movflags", "+faststart", "-f", "mp4", source]);
            var run = await FfmpegProcess.RunAsync(TestFfmpeg.Path, FfmpegProcess.Quiet([.. arguments]), TimeSpan.FromMinutes(1), null, CancellationToken.None);
            Assert.True(run.Succeeded, run.StderrTail);
            await body(source, directory);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
