using System.Globalization;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// A moving close-up saved for real and followed frame by frame: a white square on black is tracked through the saved
/// video, and its path must glide. A camera rounded to whole pixels every frame (as zoompan does) shakes: the square
/// stops, jumps and even steps back, which these catch.
/// </summary>
/// <remarks>Skipped (passing) without ffmpeg, as every ffmpeg test is.</remarks>
public sealed class ZoomSmoothnessSaveTests
{
    private const int SECONDS = 6;
    private const int WIDTH = 640;
    private const int HEIGHT = 360;
    private const int FPS = 30;

    /// <summary>Brightness under this is the black background, left out of the square's centre.</summary>
    private const double BACKGROUND_LUMA = 40;

    /// <summary>The most the square's speed may change from one frame to the next, in pixels: a glide, not a shake.</summary>
    private const double MAX_ACCELERATION_PX = 0.6;

    /// <summary>The frames measured: the glide, clear of the close-up easing in and out at its ends.</summary>
    private const int FIRST_MEASURED_FRAME = 20;
    private const int LAST_MEASURED_FRAME = 160;

    [Fact]
    public async Task MovingCloseUp_GlidesSmoothly_WithoutShakeAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "square.mp4");
            await MakeSquareClipAsync(source);
            var zoom = new PictureZoom(
                Guid.NewGuid(), new PictureRect(0.1, 0.2, 0.5, 0.5), new TimeRange(0, SECONDS * 1_000), new PictureRect(0.3, 0.25, 0.45, 0.45));
            var edits = EditDecisionList.Whole(SECONDS * 1_000);
            edits = edits.WithLooks(edits.Looks.WithZoom(zoom));

            var saved = Path.Combine(directory, "saved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);
            var result = await cutter.CutAsync(TestFfmpeg.Path, source, edits, new VideoSaveOptions(SaveQuality.Best), saved, null, CancellationToken.None);
            Assert.True(result.Succeeded, result.Detail);

            var centres = await TrackSquareAsync(saved, directory);
            Assert.True(centres.Count > LAST_MEASURED_FRAME + 2, $"Only {centres.Count} frames were saved.");

            var velocities = new List<double>();
            for (var frame = FIRST_MEASURED_FRAME; frame < LAST_MEASURED_FRAME; frame++)
            {
                velocities.Add(centres[frame + 1] - centres[frame]);
            }

            // The camera pans right the whole time, so the square only ever moves left: never stops or steps back.
            Assert.All(velocities, velocity => Assert.True(velocity < 0, $"The square stepped back or stopped: {velocity:0.###} px in a frame."));
            var worst = velocities.Zip(velocities.Skip(1), (before, after) => Math.Abs(after - before)).Max();
            Assert.True(worst <= MAX_ACCELERATION_PX, $"The square's speed jumped by {worst:0.###} px between frames: the camera shakes.");
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    private static async Task MakeSquareClipAsync(string path)
    {
        var picture = string.Create(
            CultureInfo.InvariantCulture, $"color=black:size={WIDTH}x{HEIGHT}:rate={FPS},drawbox=x=300:y=160:w=40:h=40:color=white:t=fill");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet(
                "-y", "-f", "lavfi", "-i", picture, "-t", SECONDS.ToString(CultureInfo.InvariantCulture),
                "-c:v", "libx264", "-preset", "ultrafast", "-crf", "10", "-pix_fmt", "yuv420p", "-movflags", "+faststart", path),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
    }

    /// <summary>The square's centre across, in pixels, in every frame of <paramref name="path"/>.</summary>
    private static async Task<List<double>> TrackSquareAsync(string path, string directory)
    {
        var raw = Path.Combine(directory, "frames.gray");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-i", path, "-f", "rawvideo", "-pix_fmt", "gray", raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);

        var bytes = await File.ReadAllBytesAsync(raw);
        const int frameBytes = WIDTH * HEIGHT;
        List<double> centres = [];
        for (var offset = 0; offset + frameBytes <= bytes.Length; offset += frameBytes)
        {
            double weight = 0;
            double sum = 0;
            for (var y = 0; y < HEIGHT; y++)
            {
                for (var x = 0; x < WIDTH; x++)
                {
                    var level = bytes[offset + (y * WIDTH) + x] - BACKGROUND_LUMA;
                    if (level > 0)
                    {
                        weight += level;
                        sum += level * x;
                    }
                }
            }

            centres.Add(weight > 0 ? sum / weight : double.NaN);
        }

        return centres;
    }
}
