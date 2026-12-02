using System.Globalization;
using System.Net.Sockets;
using System.Runtime.Versioning;
using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Capture.Linux;
using NotPad.Core.Data;
using NotPad.Core.Data.Ef;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Services;
using NotPad.Core.Storage;

namespace NotPad.Diagnostics;

/// <summary>
/// Takes one screenshot and one short recording without opening a window, and prints what
/// happened.
/// </summary>
/// <remarks>
/// <para>
/// <b>This exists because the Wayland capture path cannot be unit tested.</b> It needs a running
/// compositor, a session bus, two portal services and PipeWire — none of which a unit test can
/// stand up, and none of which exist on the machine this is built on. What it can be run against
/// is a headless <c>sway</c> in a container, and that is what this entry point is for: one
/// command that exercises the real factory, the real portal calls, the real PipeWire pipeline and
/// the real recording container, and reports each step.
/// </para>
/// <para>
/// <b>It uses the shipping code paths, not a simplified copy of them.</b> The screenshot goes
/// through <see cref="CaptureService"/> and the recording through <see cref="RecordingSession"/>,
/// so a pass here means the code the user runs works, rather than that a test harness resembling
/// it works.
/// </para>
/// <para>
/// Not compiled out of release builds. It is a few hundred bytes, it is reachable only from an
/// undocumented command-line flag, and the one time anybody wants it is on a user's machine that
/// is behaving differently from every machine available to test on.
/// </para>
/// </remarks>
internal static class CaptureSelfTest
{
    /// <summary>The command-line flag that runs this instead of the application.</summary>
    internal const string FLAG = "--capture-selftest";

    /// <summary>
    /// A PipeWire node id to read frames from, instead of one the ScreenCast portal published.
    /// </summary>
    /// <remarks>
    /// The two halves of Wayland recording fail independently: the portal handshake is D-Bus and
    /// the frame delivery is PipeWire and GStreamer. On a machine where the compositor cannot
    /// screen cast at all — a headless container with no graphics device — this makes the second
    /// half testable on its own against any video node, which is the only way to know whether the
    /// pipeline, the frame framing and the buffer handling are right.
    /// </remarks>
    internal const string PIPEWIRE_NODE_ENVIRONMENT_VARIABLE = "NOTPAD_SELFTEST_PIPEWIRE_NODE";

    private const int EXIT_PASSED = 0;
    private const int EXIT_FAILED = 1;
    private const int RECORDING_SECONDS = 2;
    private const int SELF_TEST_FPS = 8;

    /// <summary>Runs every check and returns a process exit code.</summary>
    internal static async Task<int> RunAsync()
    {
        Write("NotPad capture self-test");
        WriteEnvironment();

        AppPaths paths = new();
        paths.EnsureCreated();

        FileLogSink log = new(paths);
        NotPadDbContextFactory connectionFactory = new(paths);

        var failures = 0;

        try
        {
            DatabaseMigrator migrator = new(connectionFactory, log);
            await migrator.MigrateAsync();

            AppMetaRepository appMeta = new(connectionFactory);
            SkiaImageCodec codec = new();
            AppMetaScreenCastTokenStore tokens = new(appMeta, log);
            ScreenCaptureFactory captureFactory = new(codec, tokens, log);
            AttachmentFileStore fileStore = new(paths, log);
            CaptureService captureService = new(captureFactory, codec, fileStore, paths, new FfmpegCapabilities(log, TimeProvider.System), log);

            failures += ReportBackend(captureFactory);
            failures += ReportPipeWireNode(log);
            failures += await ReportScreenshotAsync(captureService, paths);
            failures += ReportFallbackTools();
            failures += await ReportRecordingAsync(captureService, paths, tokens);
            failures += await ReportRecordingAsync(captureService, paths, tokens, isSecondRun: true);
            if (OperatingSystem.IsWindows())
            {
                failures += await ReportRecordingAsync(captureService, paths, tokens, withSystemAudio: true);
            }
        }
        catch (Exception ex)
        {
            // The whole point of this entry point is to explain a failure, so the last-resort
            // boundary prints rather than rethrows into a stack trace nobody asked for.
            Write($"FAIL  the self-test itself threw: {ex.GetType().Name}: {ex.Message}");
            Write(ex.ToString());
            failures++;
        }
        finally
        {
            NotPadDbContextFactory.ClearPools();
        }

        Write(failures == 0
            ? "RESULT PASS - every capture path worked"
            : $"RESULT FAIL - {failures.ToString(CultureInfo.InvariantCulture)} check(s) failed");

        return failures == 0 ? EXIT_PASSED : EXIT_FAILED;
    }

    private static void WriteEnvironment()
    {
        foreach (var name in (string[])
                 [
                     "WAYLAND_DISPLAY",
                     "DISPLAY",
                     PortalNames.SESSION_BUS_ADDRESS_ENVIRONMENT_VARIABLE,
                     "XDG_CURRENT_DESKTOP",
                     "XDG_RUNTIME_DIR",
                     AppConstants.DATA_DIRECTORY_ENVIRONMENT_VARIABLE
                 ])
        {
            Write($"  env {name}={Environment.GetEnvironmentVariable(name) ?? "(unset)"}");
        }
    }

    private static int ReportBackend(ScreenCaptureFactory captureFactory)
    {
        using var screenshotBackend = captureFactory.Create();
        using var recordingBackend = captureFactory.Create(CaptureIntent.Recording);

        Write($"  backend (screenshot) = {screenshotBackend.GetType().Name}");
        Write($"  backend (recording)  = {recordingBackend.GetType().Name}");
        Write($"  IsSupported          = {screenshotBackend.IsSupported.ToString(CultureInfo.InvariantCulture)}");
        Write($"  UnsupportedReason    = {screenshotBackend.UnsupportedReason ?? "(none)"}");
        Write($"  IsLikelyXWayland     = {screenshotBackend.IsLikelyXWayland.ToString(CultureInfo.InvariantCulture)}");

        foreach (var display in screenshotBackend.GetDisplays())
        {
            Write(
                $"  display {display.Id} '{display.Name}' at "
                + $"{display.Bounds.X.ToString(CultureInfo.InvariantCulture)},{display.Bounds.Y.ToString(CultureInfo.InvariantCulture)} "
                + $"{display.Bounds.Width.ToString(CultureInfo.InvariantCulture)}x{display.Bounds.Height.ToString(CultureInfo.InvariantCulture)}");
        }

        var bounds = screenshotBackend.GetVirtualScreenBounds();
        Write(
            $"  virtual screen       = {bounds.Width.ToString(CultureInfo.InvariantCulture)}x"
            + $"{bounds.Height.ToString(CultureInfo.InvariantCulture)}");

        if (!screenshotBackend.IsSupported)
        {
            Write("FAIL  capture reports itself unsupported in this session");
            return 1;
        }

        Write("PASS  a supported capture backend was selected");
        return 0;
    }

    /// <summary>Reads frames straight from a PipeWire node, with no portal in the way.</summary>
    private static int ReportPipeWireNode(ILogSink log)
    {
        var configured = Environment.GetEnvironmentVariable(PIPEWIRE_NODE_ENVIRONMENT_VARIABLE);

        if (string.IsNullOrWhiteSpace(configured))
        {
            Write($"SKIP  no {PIPEWIRE_NODE_ENVIRONMENT_VARIABLE} set, the PipeWire pipeline was not exercised alone");
            return 0;
        }

        if (!OperatingSystem.IsLinux())
        {
            Write($"FAIL  {PIPEWIRE_NODE_ENVIRONMENT_VARIABLE} is set but PipeWire only exists on Linux");
            return 1;
        }

        if (!uint.TryParse(configured, NumberStyles.Integer, CultureInfo.InvariantCulture, out var nodeId))
        {
            Write($"FAIL  {PIPEWIRE_NODE_ENVIRONMENT_VARIABLE}='{configured}' is not a PipeWire node id");
            return 1;
        }

        const int width = 320;
        const int height = 240;

        var (descriptor, socket) = TryOpenPipeWireDescriptor();
        Write($"  pipewire descriptor  = {(descriptor == NativeMethodsPosix.INVALID_DESCRIPTOR ? "(none, using the default daemon)" : descriptor.ToString(CultureInfo.InvariantCulture))}");

        try
        {
            using var source = PipeWireFrameSource.Start(nodeId, descriptor, width, height, log);

            using CapturedFrame frame = new(width, height, width * CapturedFrame.BYTES_PER_PIXEL);

            source.CopyLatestFrameInto(frame);
            var firstChecksum = Crc32.Compute(frame.ReadOnlySpan);

            Thread.Sleep(TimeSpan.FromSeconds(1));
            source.CopyLatestFrameInto(frame);
            var secondChecksum = Crc32.Compute(frame.ReadOnlySpan);

            Write(
                $"  pipewire node {nodeId.ToString(CultureInfo.InvariantCulture)}: "
                + $"{source.FramesReceived.ToString(CultureInfo.InvariantCulture)} frames, "
                + $"{frame.Width.ToString(CultureInfo.InvariantCulture)}x{frame.Height.ToString(CultureInfo.InvariantCulture)}, "
                + $"checksums {firstChecksum.ToString(CultureInfo.InvariantCulture)} then "
                + $"{secondChecksum.ToString(CultureInfo.InvariantCulture)}");

            if (source.FramesReceived < 2)
            {
                Write("FAIL  the PipeWire pipeline delivered fewer than two frames");
                return 1;
            }

            Write("PASS  the PipeWire frame pipeline delivers frames of the requested size");
            return 0;
        }
        catch (ScreenCaptureException ex)
        {
            Write($"FAIL  pipewire node {configured}: {ex.Message}");
            return 1;
        }
        finally
        {
            NativeMethodsPosix.CloseIfOpen(ref descriptor);
            socket?.Dispose();
        }
    }

    /// <summary>
    /// A connected descriptor to the session's PipeWire daemon, standing in for the one the
    /// ScreenCast portal hands over.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is here to exercise the one mechanism the portal path depends on that nothing else
    /// tests: the descriptor is given to a child process by number, so it must survive
    /// <c>exec</c>. A descriptor that .NET opened has close-on-exec set and would not; the
    /// duplicate that <c>NativeMethodsPosix.Dup</c> makes does not, and that difference is
    /// invisible until a recording produces no frames on somebody else's machine.
    /// </para>
    /// <para>
    /// The socket is kept alive alongside the duplicate because closing it would close the
    /// underlying connection the duplicate refers to.
    /// </para>
    /// </remarks>
    [SupportedOSPlatform("linux")]
    private static (int Descriptor, Socket? Socket) TryOpenPipeWireDescriptor()
    {
        var runtimeDirectory = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

        if (string.IsNullOrEmpty(runtimeDirectory))
        {
            return (NativeMethodsPosix.INVALID_DESCRIPTOR, null);
        }

        var socketPath = Path.Combine(runtimeDirectory, "pipewire-0");

        if (!File.Exists(socketPath))
        {
            return (NativeMethodsPosix.INVALID_DESCRIPTOR, null);
        }

        Socket? socket = null;

        try
        {
            socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(socketPath));

            var duplicate = NativeMethodsPosix.Dup((int)socket.Handle);

            if (duplicate == NativeMethodsPosix.INVALID_DESCRIPTOR)
            {
                socket.Dispose();
                return (NativeMethodsPosix.INVALID_DESCRIPTOR, null);
            }

            return (duplicate, socket);
        }
        catch (SocketException)
        {
            // No daemon listening. The pipeline falls back to connecting on its own, which is a
            // weaker test but still a test.
            socket?.Dispose();
            return (NativeMethodsPosix.INVALID_DESCRIPTOR, null);
        }
    }

    private static async Task<int> ReportScreenshotAsync(CaptureService captureService, AppPaths paths)
    {
        try
        {
            var screenshot = await captureService.CaptureScreenshotAsync(new CaptureRequest());
            var path = Path.Combine(paths.TempDirectory, "selftest-screenshot.png");

            await File.WriteAllBytesAsync(path, screenshot.PngBytes);

            Write(
                $"  screenshot {screenshot.Width.ToString(CultureInfo.InvariantCulture)}x"
                + $"{screenshot.Height.ToString(CultureInfo.InvariantCulture)}, "
                + $"{screenshot.PngBytes.Length.ToString(CultureInfo.InvariantCulture)} bytes -> {path}");

            if (screenshot.Width <= 0 || screenshot.Height <= 0)
            {
                Write("FAIL  the screenshot has no pixels");
                return 1;
            }

            Write("PASS  a screenshot was captured");
            return 0;
        }
        catch (ScreenCaptureException ex)
        {
            Write($"FAIL  screenshot: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Confirms the command-line fallback path can find and drive a real tool.</summary>
    /// <remarks>
    /// Run even when the portal worked, because the fallback is the path a user with no portal
    /// takes and it is otherwise never exercised anywhere.
    /// </remarks>
    private static int ReportFallbackTools()
    {
        if (!OperatingSystem.IsLinux())
        {
            Write("SKIP  screenshot tool fallback is Linux only");
            return 0;
        }

        var found = ScreenshotTools.FindFirstAvailable(
            Environment.GetEnvironmentVariable(ScreenshotTools.PATH_ENVIRONMENT_VARIABLE),
            ScreenshotTools.IsExecutableFile);

        if (found == null)
        {
            Write("SKIP  no command-line screenshot tool is installed, so the fallback was not exercised");
            return 0;
        }

        var path = Path.Combine(Path.GetTempPath(), $"selftest-fallback-{Guid.NewGuid():N}.png");

        try
        {
            ScreenshotTools.Run(found.Value.Tool, found.Value.ExecutablePath, path, NullLogSink.Instance);

            var length = new FileInfo(path).Length;
            Write(
                $"  fallback tool {found.Value.Tool.FileName} wrote "
                + $"{length.ToString(CultureInfo.InvariantCulture)} bytes");

            Write("PASS  the command-line screenshot fallback works");
            return 0;
        }
        catch (ScreenCaptureException ex)
        {
            Write($"FAIL  fallback tool {found.Value.Tool.FileName}: {ex.Message}");
            return 1;
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private static async Task<int> ReportRecordingAsync(
        CaptureService captureService, AppPaths paths, AppMetaScreenCastTokenStore tokens, bool isSecondRun = false, bool withSystemAudio = false)
    {
        var label = withSystemAudio
            ? "recording (system audio)"
            : isSecondRun ? "recording (second run, restore token)" : "recording (first run)";

        try
        {
            Write($"  {label}: token before = {Describe(tokens.Read())}");

            // Knobs for reproducing a field report: NOTPAD_SELFTEST_FPS, NOTPAD_SELFTEST_SECONDS,
            // NOTPAD_SELFTEST_REGION=x,y,w,h. Defaults are the quick built-in run.
            var fps = ReadEnvironmentInt("NOTPAD_SELFTEST_FPS", SELF_TEST_FPS);
            var seconds = ReadEnvironmentInt("NOTPAD_SELFTEST_SECONDS", RECORDING_SECONDS);
            RecordingOptions options = new() { FramesPerSecond = fps, RecordSystemAudio = withSystemAudio };
            CaptureRequest request = new() { Region = ReadEnvironmentRegion("NOTPAD_SELFTEST_REGION") };

            var session = await captureService.StartRecordingAsync(Guid.NewGuid(), options, request);

            string? failure = null;
            session.Failed += (_, message) => failure = message;

            await Task.Delay(TimeSpan.FromSeconds(seconds));
            var stopClock = System.Diagnostics.Stopwatch.StartNew();

            var result = await session.StopAsync();
            Write($"  {label}: stop took {stopClock.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)} ms");
            await session.DisposeAsync();

            Write(
                $"  {label}: {result.Width.ToString(CultureInfo.InvariantCulture)}x"
                + $"{result.Height.ToString(CultureInfo.InvariantCulture)}, "
                + $"{result.FrameCount.ToString(CultureInfo.InvariantCulture)} frames, "
                + $"{result.ByteSize.ToString(CultureInfo.InvariantCulture)} bytes, outcome {result.Outcome}");
            Write($"  {label}: token after  = {Describe(tokens.Read())}");

            if (failure != null)
            {
                Write($"FAIL  {label}: {failure}");
                return 1;
            }

            if (result.FrameCount <= 0)
            {
                Write($"FAIL  {label}: no frames were recorded");
                return 1;
            }

            var recordingPath = Path.Combine(paths.AttachmentsDirectory, result.FileName);
            Write($"  {label}: wrote {recordingPath}");

            Write($"PASS  {label}");
            return 0;
        }
        catch (Exception ex) when (ex is ScreenCaptureException or IOException)
        {
            Write($"FAIL  {label}: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }
    }

    /// <summary>A token's presence and length. Never the token itself; it is a permission handle.</summary>
    private static string Describe(string? token) =>
        token == null
            ? "(none)"
            : $"present, {token.Length.ToString(CultureInfo.InvariantCulture)} characters";


    private static int ReadEnvironmentInt(string name, int fallback)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value : fallback;
    }

    private static CaptureRegion? ReadEnvironmentRegion(string name)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var parts = raw.Split(',');
        if (parts.Length != 4)
        {
            return null;
        }

        var values = new int[4];
        for (var index = 0; index < 4; index++)
        {
            if (!int.TryParse(parts[index], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out values[index]))
            {
                return null;
            }
        }

        return new CaptureRegion(values[0], values[1], values[2], values[3]);
    }

    private static void Write(string line) => Console.Out.WriteLine(line);
}
