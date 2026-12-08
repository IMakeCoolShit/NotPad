using System.Globalization;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Real MP4 saves with parts sped up, close-ups, marks and the sound cleaned up: the saved file's length, frames and
/// sound are decoded and checked, so a speed-up that drifts, a zoom that never zooms or a filter that silences
/// everything fails here.
/// </summary>
/// <remarks>Skipped (passing) without ffmpeg, as every ffmpeg test is.</remarks>
public sealed class SpeedZoomMarksSaveTests
{
    private const int CLIP_SECONDS = 8;
    private const int CLIP_MS = CLIP_SECONDS * 1_000;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int SAMPLE_RATE = 48_000;
    private const int TONE_HZ = 440;

    /// <summary>How much brighter the clock clip gets each second, so a frame's brightness says which moment it shows.</summary>
    private const int LUMA_PER_SECOND = 28;

    [Fact]
    public Task SpeedUp_FourTimes_ShortensTheVideo_ShowsTheRightMoments_AndKeepsTheTonesPitchAsync() =>
        WithClipAsync(Clock, Tone, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_MS).SpeedUp(2_000, 6_000, 4);

            var (saved, result) = await SaveAsync(source, edits, directory);

            Assert.InRange(result.DurationMs, 5_000 - 150, 5_000 + 150);
            Assert.InRange(await LumaAsync(saved, 2_500, directory), LumaAt(4_000) - 14, LumaAt(4_000) + 14);
            Assert.InRange(await LumaAsync(saved, 4_000, directory), LumaAt(7_000) - 14, LumaAt(7_000) + 14);

            var samples = await DecodeSoundAsync(saved, directory);
            Assert.True(Rms(samples, 2_300, 400) > 0.05, "The sped-up part keeps its sound.");
            Assert.InRange(Frequency(samples, 2_300, 400), TONE_HZ * 0.9, TONE_HZ * 1.1);
            Assert.InRange(samples.Length / (double)SAMPLE_RATE * 1_000, 5_000 - 150, 5_000 + 150);
        });

    [Fact]
    public Task SlowMotion_Half_LengthensTheVideo_ShowsTheRightMoments_AndKeepsTheTonesPitchAsync() =>
        WithClipAsync(Clock, Tone, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_MS).SpeedUp(2_000, 4_000, SpeedRange.SLOW_MOTION);

            var (saved, result) = await SaveAsync(source, edits, directory);

            // Two seconds played at half speed take four: 8 s becomes 10 s.
            Assert.InRange(result.DurationMs, 10_000 - 150, 10_000 + 150);
            Assert.InRange(await LumaAsync(saved, 4_000, directory), LumaAt(3_000) - 14, LumaAt(3_000) + 14);
            Assert.InRange(await LumaAsync(saved, 8_000, directory), LumaAt(6_000) - 14, LumaAt(6_000) + 14);

            var samples = await DecodeSoundAsync(saved, directory);
            Assert.True(Rms(samples, 3_500, 400) > 0.05, "Slow motion keeps its sound.");
            Assert.InRange(Frequency(samples, 3_500, 400), TONE_HZ * 0.9, TONE_HZ * 1.1);
            Assert.InRange(samples.Length / (double)SAMPLE_RATE * 1_000, 10_000 - 150, 10_000 + 150);
        });

    [Fact]
    public Task SpeedRamp_GlidesIn_AndPlaysAsLongAsTheEditSaysAsync() =>
        WithClipAsync(Clock, Tone, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_MS).SpeedUp(1_000, 7_000, 4, ramp: true);
            Assert.True(edits.Pieces.Count > 10, "A ramp is played in steps.");
            Assert.InRange(edits.ResultDurationMs, 3_500, 5_500);

            var (saved, result) = await SaveAsync(source, edits, directory);

            Assert.InRange(result.DurationMs, edits.ResultDurationMs - 150, edits.ResultDurationMs + 150);
            var samples = await DecodeSoundAsync(saved, directory);
            Assert.InRange(samples.Length / (double)SAMPLE_RATE * 1_000, edits.ResultDurationMs - 150, edits.ResultDurationMs + 150);
            var middle = edits.ToResultMs(4_000)!.Value;
            Assert.InRange(Frequency(samples, middle - 200, 400), TONE_HZ * 0.9, TONE_HZ * 1.1);
        });

    [Fact]
    public Task SpeedUp_EightTimes_PlaysSilent_AndTheRestStaysInStepAsync() =>
        WithClipAsync(Clock, Tone, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_MS).SpeedUp(2_000, 6_000, 8);

            var (saved, result) = await SaveAsync(source, edits, directory);

            Assert.InRange(result.DurationMs, 4_500 - 150, 4_500 + 150);
            var samples = await DecodeSoundAsync(saved, directory);
            Assert.True(Rms(samples, 2_100, 300) < 0.005, "Eight times as fast is silent.");
            Assert.True(Rms(samples, 1_000, 400) > 0.05, "Before it, the sound plays.");
            Assert.True(Rms(samples, 3_500, 400) > 0.05, "After it, the sound plays again.");
            Assert.InRange(await LumaAsync(saved, 3_500, directory), LumaAt(7_000) - 14, LumaAt(7_000) + 14);
        });

    [Fact]
    public Task Zoom_EasesIn_ToFillThePictureWithTheArea_ThenBackOutAsync() =>
        WithClipAsync(Corner, null, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_MS);
            edits = edits.WithLooks(edits.Looks.WithZoom(new PictureZoom(Guid.NewGuid(), new PictureRect(0, 0, 0.25, 0.25), new TimeRange(2_000, 6_000))));

            var (saved, _) = await SaveAsync(source, edits, directory);

            var before = White(await GrabAsync(saved, 1_000, directory));
            var easing = White(await GrabAsync(saved, 2_200, directory));
            var zoomed = White(await GrabAsync(saved, 4_000, directory));
            var after = White(await GrabAsync(saved, 7_000, directory));

            // The white corner is 40x30: a quarter-wide close-up shows it four times as big each way.
            Assert.InRange(before, 900, 1_500);
            Assert.InRange(zoomed, 14_000, 24_000);
            Assert.InRange(easing, before + 500, zoomed - 500);
            Assert.InRange(after, 900, 1_500);
        });

    [Fact]
    public Task Marks_AreDrawnInTheirColour_OnlyWhileTheyShowAsync() =>
        WithClipAsync(Flat, null, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_MS);
            edits = edits.WithLooks(edits.Looks
                .WithMark(new PictureMark(
                    Guid.NewGuid(), MarkShape.Box, new PictureRect(0.1, 0.1, 0.4, 0.4), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Thick, new TimeRange(1_000, 3_000)))
                .WithMark(new PictureMark(
                    Guid.NewGuid(), MarkShape.Arrow, new PictureRect(0.6, 0.5, 0.3, 0.3), ArrowTip.TopRight, MarkColor.Yellow, MarkThickness.Thick, new TimeRange(1_000, 3_000))));

            var (saved, _) = await SaveAsync(source, edits, directory);

            var shown = await GrabRgbAsync(saved, 2_000, directory);
            var gone = await GrabRgbAsync(saved, 4_000, directory);
            Assert.True(CountRgb(shown, (0, 0, WIDTH / 2, HEIGHT / 2 + 20), IsRed) > 150, "A red box outline.");
            Assert.True(CountRgb(shown, (WIDTH / 2, HEIGHT / 3, WIDTH / 2, HEIGHT * 2 / 3), IsYellow) > 60, "A yellow arrow.");
            Assert.Equal(0, CountRgb(gone, (0, 0, WIDTH, HEIGHT), pixel => IsRed(pixel) || IsYellow(pixel)));
        });

    [Fact]
    public Task ReduceNoise_TakesSteadyHissDownAsync() =>
        WithClipAsync(Flat, "anoisesrc=color=white:amplitude=0.08:sample_rate=48000", async (source, directory) =>
        {
            var plain = await DecodeSoundAsync(source, directory);
            var cleaned = await DecodeSoundAsync(
                (await SaveAsync(source, EditDecisionList.Whole(CLIP_MS).WithSound(new SoundCleanup(ReduceNoise: true)), directory)).Path, directory);

            Assert.True(Rms(cleaned, 3_000, 2_000) < Rms(plain, 3_000, 2_000) * 0.6,
                $"Noise {Rms(plain, 3_000, 2_000)} before, {Rms(cleaned, 3_000, 2_000)} after.");
        });

    [Fact]
    public Task EvenVolume_BringsAQuietStretchUpTowardsTheLoudOneAsync() =>
        WithClipAsync(Flat, "sine=frequency=440:sample_rate=48000,volume='if(lt(t,4),0.4,4)':eval=frame", async (source, directory) =>
        {
            var plain = await DecodeSoundAsync(source, directory);
            var (saved, _) = await SaveAsync(source, EditDecisionList.Whole(CLIP_MS).WithSound(new SoundCleanup(EvenVolume: true)), directory);
            var evened = await DecodeSoundAsync(saved, directory);

            var before = Rms(plain, 2_000, 1_000) / Rms(plain, 6_000, 1_000);
            var after = Rms(evened, 2_000, 1_000) / Rms(evened, 6_000, 1_000);
            Assert.True(after > before * 3, $"Quiet over loud: {before} before, {after} after.");
            Assert.InRange(evened.Length / (double)SAMPLE_RATE * 1_000, CLIP_MS - 150, CLIP_MS + 150);
        });

    [Fact]
    public Task Transitions_CrossfadeBlendsTheTwoSides_DipGoesToBlack_AndTheResultIsShorterAsync() =>
        WithClipAsync(Clock, Tone, async (source, directory) =>
        {
            // Kept [0, 3000) and [5000, 8000), a 1 s transition between them: the result is 5 s, the join from 2.0 to 3.0.
            var cut = EditDecisionList.Whole(CLIP_MS).Cut(3_000, 5_000);
            var crossfade = cut.WithTransition(5_000, TransitionKind.Crossfade, 1_000);
            Assert.Equal(5_000, crossfade.ResultDurationMs);

            var (blended, result) = await SaveAsync(source, crossfade, directory);
            Assert.InRange(result.DurationMs, 4_850, 5_150);
            var middle = await LumaAsync(blended, 2_500, directory);
            Assert.InRange(middle, (LumaAt(2_500) + LumaAt(5_500)) / 2 - 18, (LumaAt(2_500) + LumaAt(5_500)) / 2 + 18);
            Assert.InRange(await LumaAsync(blended, 4_000, directory), LumaAt(7_000) - 12, LumaAt(7_000) + 12);
            var sound = await DecodeSoundAsync(blended, directory);
            Assert.True(Rms(sound, 2_300, 400) > 0.05, "The sound carries on through the crossfade.");

            var (dipped, _) = await SaveAsync(source, cut.WithTransition(5_000, TransitionKind.DipToBlack, 1_000), directory);
            var dip = await LumaAsync(dipped, 2_500, directory);
            Assert.True(dip < LumaAt(2_500) * 0.6, $"Half way through a dip the picture is dark ({dip}).");
        });

    [Fact]
    public Task AnimatedCaptionAndMark_FadeAndPopIn_AsTheyShowAsync() =>
        WithClipAsync(Flat, null, async (source, directory) =>
        {
            var looks = PictureLooks.None
                .WithCaption(new Caption(
                    Guid.NewGuid(), "HELLO", CaptionPlacement.Middle, CaptionSize.Large, new TimeRange(1_000, 6_000), new LookMotion(LookAnimation.Fade, 1_000)))
                .WithMark(new PictureMark(
                    Guid.NewGuid(), MarkShape.Box, new PictureRect(0.1, 0.1, 0.3, 0.3), ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Thick,
                    new TimeRange(1_000, 6_000), new LookMotion(LookAnimation.Pop, 1_000)));
            var edits = EditDecisionList.Whole(CLIP_MS).WithLooks(looks);

            var (saved, _) = await SaveAsync(source, edits, directory);

            var full = White(await GrabAsync(saved, 3_500, directory));
            var coming = White(await GrabAsync(saved, 1_150, directory));
            Assert.True(full > 50, $"The words show in full in the middle ({full} white pixels).");
            Assert.True(coming < full / 2, $"Just after it starts, the words are still fading in ({coming} of {full}).");
        });

    private static double LumaAt(long sourceMs) => Math.Min(255, 16 + (sourceMs / 1_000d * LUMA_PER_SECOND));

    private static async Task<(string Path, Mp4CutResult Result)> SaveAsync(string source, EditDecisionList edits, string directory)
    {
        var destination = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".mp4");
        Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);
        var result = await cutter.CutAsync(TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Best), destination, null, CancellationToken.None);
        Assert.True(result.Succeeded, result.Detail);
        return (destination, result);
    }

    private static async Task<double> LumaAsync(string path, long atMs, string directory)
    {
        var frame = await GrabAsync(path, atMs, directory);
        return frame.Average(value => (double)value);
    }

    private static int White(byte[] luma) => luma.Count(value => value > 200);

    private static async Task<byte[]> GrabAsync(string path, long atMs, string directory) =>
        await GrabRawAsync(path, atMs, directory, "gray", 1);

    private static async Task<byte[]> GrabRgbAsync(string path, long atMs, string directory) =>
        await GrabRawAsync(path, atMs, directory, "rgb24", 3);

    private static async Task<byte[]> GrabRawAsync(string path, long atMs, string directory, string format, int bytesPerPixel)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".raw");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-ss", FfmpegProcess.Seconds(atMs), "-i", path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", format, raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        var bytes = await File.ReadAllBytesAsync(raw);
        Assert.Equal(WIDTH * HEIGHT * bytesPerPixel, bytes.Length);
        return bytes;
    }

    private static bool IsRed((int R, int G, int B) pixel) => pixel.R > 170 && pixel.G < 110 && pixel.B < 110;

    private static bool IsYellow((int R, int G, int B) pixel) => pixel.R > 190 && pixel.G > 160 && pixel.B < 110;

    private static int CountRgb(byte[] rgb, (int X, int Y, int Width, int Height) box, Func<(int R, int G, int B), bool> test)
    {
        var count = 0;
        for (var y = box.Y; y < Math.Min(HEIGHT, box.Y + box.Height); y++)
        {
            for (var x = box.X; x < Math.Min(WIDTH, box.X + box.Width); x++)
            {
                var at = ((y * WIDTH) + x) * 3;
                count += test((rgb[at], rgb[at + 1], rgb[at + 2])) ? 1 : 0;
            }
        }

        return count;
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

    /// <summary>The tone's pitch over a stretch, from how often it crosses zero going up.</summary>
    private static double Frequency(float[] samples, long startMs, long lengthMs)
    {
        var first = (int)(startMs * SAMPLE_RATE / 1_000);
        var count = (int)(lengthMs * SAMPLE_RATE / 1_000);
        var crossings = 0;
        for (var index = first + 1; index < Math.Min(samples.Length, first + count); index++)
        {
            if (samples[index - 1] < 0 && samples[index] >= 0)
            {
                crossings++;
            }
        }

        return crossings / (lengthMs / 1_000d);
    }

    /// <summary>A grey that brightens steadily with time: a frame's brightness says the moment it was recorded.</summary>
    private static string Clock => string.Create(
        CultureInfo.InvariantCulture, $"color=c=black:size={WIDTH}x{HEIGHT}:rate=30,format=gray,geq=lum='16+T*{LUMA_PER_SECOND}',format=yuv420p");

    /// <summary>A flat mid colour with a small white box in the top-left corner, 40 by 30.</summary>
    private static string Corner => string.Create(
        CultureInfo.InvariantCulture, $"color=c=0x406890:size={WIDTH}x{HEIGHT}:rate=30,drawbox=x=0:y=0:w=40:h=30:color=white:t=fill");

    private static string Flat => string.Create(CultureInfo.InvariantCulture, $"color=c=0x406890:size={WIDTH}x{HEIGHT}:rate=30");

    private static string Tone => "sine=frequency=440:sample_rate=48000";

    private static async Task WithClipAsync(string picture, string? sound, Func<string, string, Task> body)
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
            if (sound != null)
            {
                arguments.AddRange(["-f", "lavfi", "-i", sound]);
            }

            arguments.AddRange(["-t", CLIP_SECONDS.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p"]);
            if (sound != null)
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
