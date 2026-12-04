using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>The MP4 export keeps the recording's own length.</summary>
public sealed class Mp4ExporterTests
{
    private const int WIDTH = 32;
    private const int HEIGHT = 24;
    private const int DURATION_MS = 10_000;
    private const int OUTPUT_FPS = 60;
    private const int TOLERANCE_MS = 100;

    [Fact]
    public async Task Export_At60Fps_LastsAsLongAsTheRecordingAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            SkiaImageCodec codec = new();
            var frame = codec.EncodeJpeg(new byte[WIDTH * HEIGHT * 4], WIDTH, HEIGHT, WIDTH * 4, quality: 80, maxLongEdge: 0);
            var nxrecPath = Path.Combine(directory, "clip" + AppConstants.RECORDING_EXTENSION);
            using (var stream = File.Create(nxrecPath))
            using (var writer = RecordingWriter.Create(stream, WIDTH, HEIGHT, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
            {
                writer.WriteFrame(0, frame);
                writer.WriteFrame(DURATION_MS / 2, frame);
                writer.Complete(DURATION_MS);
            }

            var mp4Path = Path.Combine(directory, "clip" + Mp4Exporter.MP4_EXTENSION);
            Mp4Exporter exporter = new(codec, NullLogSink.Instance);

            await exporter.ExportAsync(TestFfmpeg.Path, nxrecPath, mp4Path, OUTPUT_FPS, CancellationToken.None);

            // Stepping a whole-millisecond interval (1000 / 60 = 16) emitted 4% too many frames, so a
            // timestamped link into the export landed seconds away from the moment it named.
            var layout = Mp4BoxInspector.Inspect(mp4Path);
            Assert.InRange(layout.DurationMs, DURATION_MS - TOLERANCE_MS, DURATION_MS + TOLERANCE_MS);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
