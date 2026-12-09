using System.Globalization;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// A phone save's "Fill the frame" window glided from one aim to the next, saved for real and followed frame by frame.
/// The picture is a left-to-right ramp of greys, so a frame's mean brightness says exactly where its window is. A path
/// of straight lines between points every 100 ms changed speed in steps every third frame (a stair-step judder); a
/// glide changes speed a little every frame.
/// </summary>
/// <remarks>Skipped (passing) without ffmpeg, as every ffmpeg test is.</remarks>
public sealed class ReframeSmoothnessSaveTests
{
    private const int SECONDS = 5;
    private const int WIDTH = 640;
    private const int HEIGHT = 360;
    private const int FPS = 30;

    /// <summary>The frames counted as gliding: moving at least this share of the glide's top speed.</summary>
    private const double MOVING_SHARE = 0.15;

    /// <summary>
    /// The most a frame's change of speed may stand out from those around it (3 either side): a stair-step's lone jumps
    /// stand about three times over its flat steps' mean; a glide's change of speed is even.
    /// </summary>
    private const double MAX_LONE_JUMP = 1.8;

    /// <summary>A change of speed under this many pixels is too small to judge (or see): left out of the comparison.</summary>
    private const double SMALLEST_JUDGED_PX = 0.05;

    /// <summary>A phone window's width as a share of a wide picture's, near enough.</summary>
    private const double SHARE = 0.32;

    /// <summary>The most a frame's change of speed may outdo the larger of its neighbours', worked out exactly.</summary>
    private const double MAX_CHANGE_OVER_NEIGHBOURS = 1.6;

    /// <summary>The busy edit: this many aims, one every <see cref="BUSY_AIM_EVERY_MS"/>, swinging the window side to side.</summary>
    private const int BUSY_AIMS = 1_200;
    private const long BUSY_AIM_EVERY_MS = 50;

    /// <summary>The furthest the busy save's window may stray from the preview's, as a share of the picture's width.</summary>
    private const double BUSY_MAX_STRAY = 0.01;

    [Fact]
    public async Task PhoneWindow_GlidingBetweenAims_ChangesSpeedEveryFrame_WithoutStairStepsAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "ramp.mp4");
            await MakeRampClipAsync(source, SECONDS);
            var edits = EditDecisionList.Whole(SECONDS * 1_000);
            edits = edits.WithLooks(edits.Looks
                .WithAim(new FrameAim(Guid.NewGuid(), 0, 0.2))
                .WithAim(new FrameAim(Guid.NewGuid(), 3_000, 0.8)));

            var options = new VideoSaveOptions(SaveQuality.Best, SaveSize.Hd720, Shape: SaveShape.Tall, FillFrame: true);
            var saved = Path.Combine(directory, "saved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);
            var result = await cutter.CutAsync(TestFfmpeg.Path, source, edits, options, saved, null, CancellationToken.None);
            Assert.True(result.Succeeded, result.Detail);

            var places = await WindowPlacesAsync(saved, result.Width, result.Height, directory);
            Assert.True(places.Count >= (SECONDS * FPS) - 2, $"Only {places.Count} frames were saved.");
            var speeds = places.Zip(places.Skip(1), (before, after) => after - before).ToList();
            var top = speeds.Max(Math.Abs);
            Assert.True(top > 1, $"The window hardly moved: {top:0.###} px a frame at most.");

            var changes = speeds.Zip(speeds.Skip(1), (before, after) => after - before).ToList();
            var worst = 0d;
            for (var frame = 3; frame < changes.Count - 3; frame++)
            {
                if (Math.Abs(speeds[frame]) < top * MOVING_SHARE || Math.Abs(changes[frame]) < SMALLEST_JUDGED_PX)
                {
                    continue;
                }

                var around = Enumerable.Range(frame - 3, 7).Average(index => Math.Abs(changes[index]));
                worst = Math.Max(worst, Math.Abs(changes[frame]) / Math.Max(around, SMALLEST_JUDGED_PX));
            }

            Assert.True(
                worst <= MAX_LONE_JUMP,
                $"The window's speed jumped {worst:0.##}x its neighbours' change: it moves in stair-steps. Changes: "
                + string.Join(' ', changes.Select(change => change.ToString("0.00", CultureInfo.InvariantCulture))));
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public void PhoneWindow_AsThePreviewWorksItOut_ChangesSpeedEveryFrame()
    {
        var edits = EditDecisionList.Whole(SECONDS * 1_000);
        edits = edits.WithLooks(edits.Looks
            .WithAim(new FrameAim(Guid.NewGuid(), 0, 0.2))
            .WithAim(new FrameAim(Guid.NewGuid(), 3_000, 0.8)));
        var track = Reframe.FocusTrack(edits, SHARE);
        var places = Enumerable.Range(0, SECONDS * FPS).Select(frame => Reframe.ValueAt(track, frame * 1_000d / FPS)).ToList();
        var speeds = places.Zip(places.Skip(1), (before, after) => after - before).ToList();
        var top = speeds.Max(Math.Abs);
        var changes = speeds.Zip(speeds.Skip(1), (before, after) => after - before).ToList();

        // Moving, the speed changes by a part of what it changes by across a few frames, every frame: never by nothing
        // for two frames and then all at once.
        for (var frame = 1; frame < changes.Count - 1; frame++)
        {
            if (Math.Abs(speeds[frame]) >= top * MOVING_SHARE)
            {
                var steepest = Math.Max(Math.Abs(changes[frame - 1]), Math.Abs(changes[frame + 1]));
                Assert.True(Math.Abs(changes[frame]) <= (steepest * MAX_CHANGE_OVER_NEIGHBOURS) + 1e-6, $"The speed jumped at frame {frame}: {changes[frame]:0.######} against {steepest:0.######} around it.");
            }
        }
    }

    [Fact]
    public async Task PhoneWindow_AimedOverAThousandTimes_StillSaves_AndFollowsThePreviewAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var lengthMs = BUSY_AIMS * BUSY_AIM_EVERY_MS;
            var source = Path.Combine(directory, "ramp.mp4");
            await MakeRampClipAsync(source, (int)(lengthMs / 1_000));
            var edits = EditDecisionList.Whole(lengthMs);
            var looks = edits.Looks;
            for (var aim = 0; aim < BUSY_AIMS; aim++)
            {
                looks = looks.WithAim(new FrameAim(Guid.NewGuid(), aim * BUSY_AIM_EVERY_MS, 0.5 + (0.3 * Math.Sin(aim * 0.05))));
            }

            edits = edits.WithLooks(looks);
            Assert.Equal(BUSY_AIMS, edits.Looks.Aims.Count);

            var options = new VideoSaveOptions(SaveQuality.Balanced, SaveSize.Hd720, Shape: SaveShape.Tall, FillFrame: true);
            var saved = Path.Combine(directory, "saved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);
            var result = await cutter.CutAsync(TestFfmpeg.Path, source, edits, options, saved, null, CancellationToken.None);
            Assert.True(result.Succeeded, result.Detail);

            // The saved window's place, frame by frame, against the preview's: the same path once brightness is read as place.
            var places = await WindowPlacesAsync(saved, result.Width, result.Height, directory);
            var share = Reframe.WindowShare(options.Canvas!.Value, (WIDTH, HEIGHT))!.Value;
            var track = Reframe.FocusTrack(edits, share);
            var previewed = places.Select((_, frame) => Reframe.LeftOf(Reframe.ValueAt(track, frame * 1_000d / FPS), share) + (share / 2)).ToList();
            var (slope, offset) = Fit(previewed, places);
            var stray = places.Select((place, frame) => Math.Abs(place - ((slope * previewed[frame]) + offset)) / WIDTH).Max();
            Assert.True(stray <= BUSY_MAX_STRAY, $"The saved window strayed {stray:P1} of the width from the preview's.");
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    /// <summary>The straight line through (<paramref name="xs"/>, <paramref name="ys"/>) that fits them best.</summary>
    private static (double Slope, double Offset) Fit(List<double> xs, List<double> ys)
    {
        var (meanX, meanY) = (xs.Average(), ys.Average());
        var slope = xs.Zip(ys, (x, y) => (x - meanX) * (y - meanY)).Sum() / xs.Sum(x => (x - meanX) * (x - meanX));
        return (slope, meanY - (slope * meanX));
    }

    /// <summary>A still picture growing steadily brighter from left to right.</summary>
    private static async Task MakeRampClipAsync(string path, int seconds)
    {
        var picture = string.Create(CultureInfo.InvariantCulture, $"color=black:size={WIDTH}x{HEIGHT}:rate={FPS},format=gray,geq=lum='X*255/W'");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet(
                "-y", "-f", "lavfi", "-i", picture, "-t", seconds.ToString(CultureInfo.InvariantCulture),
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "4", "-pix_fmt", "yuv420p", "-movflags", "+faststart", path),
            TimeSpan.FromMinutes(3),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
    }

    /// <summary>Where the window's middle is across the picture, in its pixels, in every frame of <paramref name="path"/>.</summary>
    private static async Task<List<double>> WindowPlacesAsync(string path, int width, int height, string directory)
    {
        var raw = Path.Combine(directory, "frames.gray");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-i", path, "-f", "rawvideo", "-pix_fmt", "gray", raw),
            TimeSpan.FromMinutes(3),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);

        var bytes = await File.ReadAllBytesAsync(raw);
        var frameBytes = width * height;
        List<double> places = [];
        for (var offset = 0; offset + frameBytes <= bytes.Length; offset += frameBytes)
        {
            long sum = 0;
            for (var index = offset; index < offset + frameBytes; index++)
            {
                sum += bytes[index];
            }

            places.Add(sum / (double)frameBytes / 255 * WIDTH);
        }

        return places;
    }
}
