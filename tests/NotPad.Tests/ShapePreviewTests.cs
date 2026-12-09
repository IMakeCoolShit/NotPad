using System.Globalization;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The picture previewed in a phone's or square's shape as a save makes it: the frame's window aimed per part or from a
/// moment on, the shape drawn by the same rules, and a real ffmpeg save compared with the preview pixel for pixel.
/// </summary>
public sealed class ShapePreviewTests
{
    private const long LENGTH_MS = 9_000;
    private const double SHARE = 0.32;
    private const int WIDTH = 640;
    private const int HEIGHT = 360;
    private const int SECONDS = 3;
    private const long GRAB_MS = 1_500;
    private const int BLOCK = 4;

    [Fact]
    public void Aim_HoldsForItsPart_AndLeavesTheOtherPartsAlone()
    {
        var edits = EditDecisionList.Whole(LENGTH_MS).Split(3_000).Split(6_000);
        edits = edits.WithLooks(edits.Looks.WithAim(new FrameAim(Guid.NewGuid(), 3_000, 0.25)));

        var track = Reframe.FocusTrack(edits, SHARE);

        Assert.Equal(0.25, Reframe.ValueAt(track, 4_500), 2);
        Assert.Equal(0.5, Reframe.ValueAt(track, 1_000), 2);
        Assert.Equal(0.5, Reframe.ValueAt(track, 8_000), 2);
    }

    [Fact]
    public void TwoAims_InOnePart_HoldTheFirst_ThenGlideToTheSecondJustBeforeIt()
    {
        var edits = EditDecisionList.Whole(LENGTH_MS);
        edits = edits.WithLooks(edits.Looks
            .WithAim(new FrameAim(Guid.NewGuid(), 5_000, 0.8))
            .WithAim(new FrameAim(Guid.NewGuid(), 1_000, 0.2)));

        Assert.Equal([1_000L, 5_000L], edits.Looks.Aims.Select(aim => aim.AtMs));
        // Held at the first all the way through, not drifting across what lies between; the glide is due 0.6 s ahead
        // of the second (4.4 s), taking 0.6 s, so it is halfway at 4.1 s.
        Assert.Equal(0.2, Reframe.AimedAt(edits, 500)!.Value, 3);
        Assert.Equal(0.2, Reframe.AimedAt(edits, 3_000)!.Value, 3);
        Assert.Equal(0.2, Reframe.AimedAt(edits, 3_800)!.Value, 3);
        Assert.Equal(0.5, Reframe.AimedAt(edits, 4_100)!.Value, 3);
        Assert.Equal(0.8, Reframe.AimedAt(edits, 4_400)!.Value, 3);
        Assert.Equal(0.8, Reframe.AimedAt(edits, 7_000)!.Value, 3);

        // On the smoothed track too: still at the first well before, there as the second starts.
        var track = Reframe.FocusTrack(edits, SHARE);
        Assert.Equal(0.2, Reframe.ValueAt(track, 3_000), 2);
        Assert.Equal(0.8, Reframe.ValueAt(track, 5_000), 2);
        Assert.Equal(0.8, Reframe.ValueAt(track, 8_000), 2);
        Assert.Equal(edits.Looks.Aims[1].Id, Reframe.AimInForce(edits, 6_000)!.Id);
        Assert.Equal(edits.Looks.Aims[0].Id, Reframe.AimInForce(edits, 200)!.Id);
    }

    [Fact]
    public void AGlide_ThroughASpedUpStretch_KeepsItsPaceAsTheResultPlays()
    {
        // 3.5-6 s plays twice as fast, so the aim at 5 s comes at 4.25 s of the result: the glide is due at 3.65 s and
        // starts 0.6 s before, at 3.05 s, so it is halfway at 3.35 s of the result, though it straddles the change of speed.
        var edits = EditDecisionList.Whole(LENGTH_MS).SpeedUp(3_500, 6_000, 2);
        edits = edits.WithLooks(edits.Looks
            .WithAim(new FrameAim(Guid.NewGuid(), 1_000, 0.2))
            .WithAim(new FrameAim(Guid.NewGuid(), 5_000, 0.8)));

        Assert.Equal(0.5, Reframe.AimedAt(edits, edits.ToSourceMs(3_350))!.Value, 2);
    }

    [Fact]
    public async Task ABusyTrack_OfHundredsOfMoves_StillSaves_AndLandsWhereThePreviewDoesAsync()
    {
        if (TestFfmpeg.Path is not { } ffmpeg)
        {
            return;
        }

        // A frame swinging side to side every second for two minutes: far more stretches than ffmpeg nests ifs.
        List<(long Ms, double X)> track = [.. Enumerable.Range(0, 1_200).Select(step => (step * 100L, 0.5 + (0.3 * Math.Sin(step * 0.6))))];
        var expression = Reframe.Expression(track, "T");
        var directory = Directory.CreateTempSubdirectory("notpad-track-");
        try
        {
            var graph = Path.Combine(directory.FullName, "graph.txt");
            await File.WriteAllTextAsync(graph, $"[0:v]trim=start_frame=2970:end_frame=2971,format=gray,geq=lum='255*lt(abs(X/W-({expression})),0.01)'[o]");
            var run = await FfmpegProcess.RunAsync(ffmpeg, FfmpegProcess.Quiet(
                "-f", "lavfi", "-i", "color=black:size=200x2:rate=30", "-t", "100", "-/filter_complex", graph, "-map", "[o]",
                "-frames:v", "1", "-f", "rawvideo", Path.Combine(directory.FullName, "frame.raw")),
                TimeSpan.FromMinutes(2), null, CancellationToken.None);
            Assert.True(run.Succeeded, run.StderrTail);
            var row = (await File.ReadAllBytesAsync(Path.Combine(directory.FullName, "frame.raw")))[..200];
            var lit = row.Select((value, x) => (value, x)).Where(pixel => pixel.value > 128).Average(pixel => pixel.x) / 200;
            Assert.Equal(Reframe.ValueAt(track, 99_000), lit, 2);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Aim_IsAChange_AndTakenAwayLeavesNothing()
    {
        var edits = EditDecisionList.Whole(LENGTH_MS);
        var aim = new FrameAim(Guid.NewGuid(), 0, 2);
        var aimed = edits.WithLooks(edits.Looks.WithAim(aim));

        Assert.True(aimed.HasChanges);
        Assert.Equal(1, aimed.Looks.Aims[0].X);
        Assert.False(aimed.IsSameEdit(edits));
        Assert.True(aimed.WithLooks(aimed.Looks.WithoutAim(aim.Id)).IsSameEdit(edits));
    }

    [Fact]
    public async Task ProjectStore_KeepsTheAimsAsync()
    {
        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            EditProjectStore store = new(directory, NullLogSink.Instance);
            var edits = EditDecisionList.Whole(LENGTH_MS).Split(3_000);
            edits = edits.WithLooks(edits.Looks.WithAim(new FrameAim(Guid.NewGuid(), 3_000, 0.3)));
            var id = Guid.NewGuid();

            await store.SaveAsync(id, edits, CancellationToken.None);
            var loaded = await store.LoadAsync(id, LENGTH_MS, CancellationToken.None);

            Assert.NotNull(loaded);
            Assert.Equal(edits.Looks.Aims, loaded.Looks.Aims);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public void WindowShare_IsNullWhenTheShapeIsNotNarrower()
    {
        Assert.Equal(1080d * 1080 / (1920 * 1920), Reframe.WindowShare((1080, 1920), (1920, 1080))!.Value, 6);
        Assert.Null(Reframe.WindowShare((1920, 1080), (1920, 1080)));
        Assert.Null(Reframe.WindowShare((1080, 1080), (1080, 1920)));
    }

    [Fact]
    public void ShapedPreview_FillsThePhoneWithTheAimedWindow()
    {
        // Red on the left half, blue on the right: aimed left the phone is all red, aimed right all blue.
        const int width = 320;
        const int height = 180;
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < width * height; index++)
        {
            var left = index % width < width / 2;
            pixels[(index * 4) + (left ? 2 : 0)] = 0xFF;
            pixels[(index * 4) + 3] = 0xFF;
        }

        foreach (var (x, red) in new[] { (0.0, true), (1.0, false) })
        {
            var copy = (byte[])pixels.Clone();
            byte[]? crop = null;
            byte[]? shape = null;
            var moment = new PictureMoment(PictureLooks.None, 0, 1, ApplyCrop: true, Shape: new PictureShape(1080, 1920, x));

            var (shaped, shapedWidth, shapedHeight) = PictureLooksPainter.Apply(copy, width, height, moment, ref crop, ref shape);

            Assert.Equal((101, 180), (shapedWidth, shapedHeight));
            var middle = ((90 * shapedWidth) + 50) * 4;
            Assert.Equal(red ? 0xFF : 0x00, shaped[middle + 2]);
            Assert.Equal(red ? 0x00 : 0xFF, shaped[middle]);
        }
    }

    [Fact]
    public async Task Preview_MatchesTheSave_PhoneFilledAndAimedAsync() =>
        await CompareWithSaveAsync(SaveShape.Tall, fill: true, maxMeanDifference: 4);

    [Fact]
    public async Task Preview_MatchesTheSave_SquareFittedOverBlurAsync() =>
        await CompareWithSaveAsync(SaveShape.Square, fill: false, maxMeanDifference: 8);

    [Fact]
    public async Task Preview_MatchesTheSave_SquareFilledAsync() =>
        await CompareWithSaveAsync(SaveShape.Square, fill: true, maxMeanDifference: 4);

    /// <summary>
    /// Saves a still pattern with an aim and a lower third through ffmpeg in <paramref name="shape"/>, draws the preview
    /// of the same moment, and compares them at the preview's size: their mean difference per channel, and the words'.
    /// </summary>
    private static async Task CompareWithSaveAsync(SaveShape shape, bool fill, double maxMeanDifference)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "bars.mp4");
            await RunAsync(
                "-y", "-f", "lavfi",
                "-i", string.Create(CultureInfo.InvariantCulture, $"smptehdbars=size={WIDTH}x{HEIGHT}:rate=30,drawgrid=w=40:h=40:t=2:c=white@0.6"),
                "-t", SECONDS.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p", source);

            var edits = EditDecisionList.Whole(SECONDS * 1_000);
            edits = edits.WithLooks(edits.Looks
                .WithAim(new FrameAim(Guid.NewGuid(), 0, 0.3))
                .WithCaption(new Caption(
                    Guid.NewGuid(), "Find anything", CaptionPlacement.Bottom, CaptionSize.Large, new TimeRange(0, SECONDS * 1_000), Card: CaptionCard.LowerThird, Subtitle: "In a keystroke", Color: CaptionColor.Pink)));
            var options = new VideoSaveOptions(SaveQuality.Best, SaveSize.Hd720, Shape: shape, FillFrame: fill);
            var saved = Path.Combine(directory, "saved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);
            var result = await cutter.CutAsync(TestFfmpeg.Path, source, edits, options, saved, null, CancellationToken.None);
            Assert.True(result.Succeeded, result.Detail);
            Assert.Equal(options.Canvas, (result.Width, result.Height));

            // The preview of the same moment, from the source frame as the editor gets it.
            var frame = await GrabAsync(source, GRAB_MS, WIDTH, HEIGHT, directory);
            var canvas = options.Canvas!.Value;
            var share = Reframe.WindowShare(canvas, (WIDTH, HEIGHT));
            double? x = fill && share is { } windowShare ? Reframe.ValueAt(Reframe.FocusTrack(edits, windowShare), GRAB_MS) : null;
            byte[]? crop = null;
            byte[]? shaped = null;
            var moment = new PictureMoment(edits.Looks, GRAB_MS, 1, ApplyCrop: true, Shape: new PictureShape(canvas.Width, canvas.Height, x));
            var (preview, previewWidth, previewHeight) = PictureLooksPainter.Apply(frame, WIDTH, HEIGHT, moment, ref crop, ref shaped);

            var save = await GrabAsync(saved, GRAB_MS, previewWidth, previewHeight, directory);
            var difference = MeanDifference(preview, save, previewWidth, 0, previewHeight);

            Assert.True(difference <= maxMeanDifference, $"{shape} fill={fill}: preview and save differ by {difference:0.0} on average");

            // The words, at the bottom, match as closely as the rest: laid out on the shape alike.
            var words = MeanDifference(preview, save, previewWidth, previewHeight * 6 / 10, previewHeight);
            Assert.True(words <= maxMeanDifference * 1.5, $"{shape} fill={fill}: the words differ by {words:0.0} on average");
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    /// <summary>
    /// The mean difference per colour channel between two BGRA pictures over rows <paramref name="fromRow"/> to
    /// <paramref name="toRow"/>, each compared in blocks of <see cref="BLOCK"/> pixels a side: what is where and in what
    /// colour, not where a sharp edge falls within half a pixel after two different scalers.
    /// </summary>
    private static double MeanDifference(byte[] a, byte[] b, int width, int fromRow, int toRow)
    {
        double total = 0;
        var count = 0;
        for (var row = fromRow; row + BLOCK <= toRow; row += BLOCK)
        {
            for (var column = 0; column + BLOCK <= width; column += BLOCK)
            {
                for (var channel = 0; channel < 3; channel++)
                {
                    total += Math.Abs(BlockMean(a, width, row, column, channel) - BlockMean(b, width, row, column, channel));
                    count++;
                }
            }
        }

        return total / Math.Max(1, count);
    }

    private static double BlockMean(byte[] pixels, int width, int row, int column, int channel)
    {
        var sum = 0;
        for (var y = row; y < row + BLOCK; y++)
        {
            for (var x = column; x < column + BLOCK; x++)
            {
                sum += pixels[(((y * width) + x) * 4) + channel];
            }
        }

        return sum / (double)(BLOCK * BLOCK);
    }

    /// <summary>The frame at <paramref name="atMs"/>, scaled to <paramref name="width"/> by <paramref name="height"/>, as BGRA.</summary>
    private static async Task<byte[]> GrabAsync(string path, long atMs, int width, int height, string directory)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".bgra");
        await RunAsync(
            "-y", "-ss", FfmpegProcess.Seconds(atMs), "-i", path, "-frames:v", "1",
            "-vf", string.Create(CultureInfo.InvariantCulture, $"scale={width}:{height}:flags=area"), "-f", "rawvideo", "-pix_fmt", "bgra", raw);
        var bytes = await File.ReadAllBytesAsync(raw);
        Assert.Equal(width * height * 4, bytes.Length);
        return bytes;
    }

    private static async Task RunAsync(params string[] arguments)
    {
        var run = await FfmpegProcess.RunAsync(TestFfmpeg.Path!, FfmpegProcess.Quiet(arguments), TimeSpan.FromMinutes(2), null, CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
    }
}
