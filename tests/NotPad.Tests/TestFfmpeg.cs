using System.Globalization;
using NotPad.Core.Recording;

namespace NotPad.Tests;

/// <summary>The ffmpeg the app itself would use, and synthetic clips made with it.</summary>
/// <remarks>
/// Every test that needs ffmpeg starts with <c>if (TestFfmpeg.Path == null) { return; }</c>, so
/// the suite passes on a machine without it rather than failing for an environmental reason.
/// Clips come from lavfi (<c>testsrc2</c>, <c>sine</c>), never from the screen or a real device.
/// </remarks>
internal static class TestFfmpeg
{
    private const int CLIP_TIMEOUT_MS = 60_000;
    private const int GOP_SECONDS = 2;

    public static string? Path { get; } = Mp4Exporter.FindFfmpeg();

    /// <summary>Writes an H.264 clip with a keyframe every two seconds, optionally with a tone, fragmented like a live recording or not.</summary>
    public static async Task MakeClipAsync(
        string path, int seconds, int width, int height, int fps, bool withAudio, bool fragmented, CancellationToken cancellationToken)
    {
        var ffmpeg = Path ?? throw new InvalidOperationException("ffmpeg is not available.");
        List<string> arguments =
        [
            "-y", "-f", "lavfi", "-i", string.Create(CultureInfo.InvariantCulture, $"testsrc2=size={width}x{height}:rate={fps}")
        ];
        if (withAudio)
        {
            arguments.AddRange(["-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000"]);
        }

        arguments.AddRange(
        [
            "-t", seconds.ToString(CultureInfo.InvariantCulture),
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-g", (fps * GOP_SECONDS).ToString(CultureInfo.InvariantCulture)
        ]);
        if (withAudio)
        {
            arguments.AddRange(["-c:a", "aac"]);
        }

        arguments.AddRange(["-movflags", fragmented ? "+frag_keyframe+empty_moov+default_base_moof" : "+faststart", "-f", "mp4", path]);

        var run = await FfmpegProcess.RunAsync(
            ffmpeg, FfmpegProcess.Quiet([.. arguments]), TimeSpan.FromMilliseconds(CLIP_TIMEOUT_MS), null, cancellationToken);
        if (!run.Succeeded)
        {
            throw new InvalidOperationException($"ffmpeg could not make the test clip: {run.StderrTail}");
        }
    }

    /// <summary>A fresh directory under the OS temp folder for one test's files.</summary>
    public static string CreateScratchDirectory()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "notpad-video-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    public static void DeleteScratchDirectory(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"TestFfmpeg - cleanup skipped - Path={directory} Error={exception.Message}");
        }
    }
}
