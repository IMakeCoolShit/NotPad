using NotPad.Core;
using NotPad.Core.Capture.Windows;
using NotPad.Core.Recording;
using NotPad.Core.Storage;
using Xunit;

namespace NotPad.Tests;

/// <summary>A real ffmpeg screen recording, from capture plan to committed MP4.</summary>
/// <remarks>
/// <para>
/// Everything else about the ffmpeg recorder is tested piecewise: the argument builder is pure and the finaliser
/// works on clips ffmpeg makes from a test pattern. This is the one test that proves the capture plan
/// (<see cref="FfmpegRecordingSetup"/>), the command line, the stop signal and the commit agree on a real desktop.
/// </para>
/// <para>
/// It captures the screen, so it runs only when <c>NOTPAD_TEST_REAL_CAPTURE=1</c> is set, on Windows, with ffmpeg
/// present. It records; it never sends input to the desktop.
/// </para>
/// </remarks>
public sealed class FfmpegRecordingSessionTests : IAsyncLifetime
{
    private const string REAL_CAPTURE_VARIABLE = "NOTPAD_TEST_REAL_CAPTURE";
    private const string ENABLED_VALUE = "1";
    private const int RECORD_MS = 4_000;
    private const int MIN_RECORDED_MS = 2_000;

    private readonly TestEnvironment _environment = new();

    public Task InitializeAsync() => _environment.MigrateAsync(CancellationToken.None);

    public Task DisposeAsync()
    {
        _environment.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Record_RealScreen_CommitsAPlayableMp4Async()
    {
        if (!OperatingSystem.IsWindows() || TestFfmpeg.Path == null
            || Environment.GetEnvironmentVariable(REAL_CAPTURE_VARIABLE) != ENABLED_VALUE)
        {
            return;
        }

        var displays = new WindowsGdiScreenCapture().GetDisplays();
        var primary = displays.First(display => display.IsPrimary);
        FfmpegCapabilities capabilities = new(_environment.Log, TimeProvider.System);
        AttachmentFileStore store = new(_environment.Paths, _environment.Log);
        var fileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
        var outputPath = Path.Combine(_environment.Paths.TempDirectory, fileName);

        RecordingResult result;
        await using (var session = await FfmpegRecordingSession.StartAsync(
            TestFfmpeg.Path, capabilities, store, outputPath, fileName, primary.Bounds, displays, new RecordingOptions(), _environment.Log,
            CancellationToken.None))
        {
            await Task.Delay(RECORD_MS, CancellationToken.None);
            Assert.True(session.IsRunning, "ffmpeg exited before it was stopped");

            result = await session.StopAsync();
        }

        Assert.Equal(RecordingOutcome.Committed, result.Outcome);
        Assert.True(result.DurationMs >= MIN_RECORDED_MS, "the recording should hold most of the seconds recorded");
        Assert.True(new FileInfo(store.GetFullPath(result.FileName)).Length > 0);
        var layout = Mp4BoxInspector.Inspect(store.GetFullPath(result.FileName));
        Assert.True(layout.MoovBeforeMdat && !layout.IsFragmented, "a stopped recording is finalised for seeking");
        Assert.False(File.Exists(outputPath), "the fragmented temp file is consumed by the commit");
    }
}
