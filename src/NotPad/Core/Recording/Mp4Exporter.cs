using System.Diagnostics;
using System.Globalization;
using NotPad.Core.Imaging;

namespace NotPad.Core.Recording;

/// <summary>Turns an <c>.nxrec</c> into an H.264 MP4 by piping raw frames into an installed ffmpeg.</summary>
/// <remarks>
/// <para>
/// ffmpeg is found on <c>PATH</c>, never bundled: the project deliberately does not ship it. When
/// it is absent the caller says so once and the <c>.nxrec</c> stands on its own, exactly as before.
/// </para>
/// <para>
/// The container elides duplicate frames, so frames are not evenly spaced. The export walks a
/// fixed time grid and re-emits the frame in force at each tick, which is what turns "the screen
/// did not change for four seconds" back into four seconds of video.
/// </para>
/// </remarks>
internal sealed class Mp4Exporter(IImageCodec codec, ILogSink log)
{
    internal const string MP4_EXTENSION = ".mp4";
    internal const string FFMPEG_NAME = "ffmpeg";

    /// <summary>Sub-folder of the install folder the Windows build script drops ffmpeg into.</summary>
    internal const string BUNDLED_DIRECTORY_NAME = "ffmpeg";
    /// <summary>Set by the user's own ffmpeg location when PATH does not carry one.</summary>
    internal const string FFMPEG_PATH_VARIABLE = "NOTPAD_FFMPEG";
    private const int CRF_QUALITY = 23;
    private const int STDERR_TAIL_CHARS = 600;
    private const int BYTES_PER_PIXEL = 4;

    /// <summary>The full path of ffmpeg on <c>PATH</c>, or null.</summary>
    public static string? FindFfmpeg()
    {
        var explicitPath = Environment.GetEnvironmentVariable(FFMPEG_PATH_VARIABLE);
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            return explicitPath;
        }

        // Both installers ship ffmpeg next to the application. On Windows that copy is the one
        // used, and PATH is only consulted when nothing was bundled. On Linux the order is the
        // other way round: the distribution's ffmpeg is linked against PulseAudio and captures
        // system audio natively, while the bundled static build reaches it through ALSA; the
        // bundled one is the guarantee that recording works on a machine with no ffmpeg at all.
        var executable = OperatingSystem.IsWindows() ? FFMPEG_NAME + ".exe" : FFMPEG_NAME;
        string[] bundledCandidates =
        [
            Path.Combine(AppContext.BaseDirectory, BUNDLED_DIRECTORY_NAME, executable),
            Path.Combine(AppContext.BaseDirectory, executable)
        ];

        if (!OperatingSystem.IsWindows())
        {
            var systemFfmpeg = FindOnPath(FFMPEG_NAME);
            if (systemFfmpeg != null)
            {
                return systemFfmpeg;
            }
        }

        foreach (var bundled in bundledCandidates)
        {
            if (File.Exists(bundled))
            {
                return bundled;
            }
        }

        var fromPath = FindOnPath(FFMPEG_NAME);
        if (fromPath != null)
        {
            return fromPath;
        }

        // A winget install lands here and only reaches PATH for processes started afterwards.
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var link = Path.Combine(localAppData, "Microsoft", "WinGet", "Links", FFMPEG_NAME + ".exe");
            if (File.Exists(link))
            {
                return link;
            }

            var packages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(packages))
            {
                foreach (var candidate in Directory.EnumerateFiles(packages, FFMPEG_NAME + ".exe", SearchOption.AllDirectories))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>The full path of <paramref name="executableName"/> (no extension) on <c>PATH</c>, or null.</summary>
    internal static string? FindOnPath(string executableName)
    {
        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        string[] names = OperatingSystem.IsWindows() ? [executableName + ".exe", executableName] : [executableName];

        foreach (var directory in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var name in names)
            {
                var candidate = Path.Combine(directory.Trim(), name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <exception cref="InvalidOperationException">ffmpeg exited with an error; its last lines are in the message.</exception>
    public async Task ExportAsync(string ffmpegPath, string nxrecPath, string mp4Path, int framesPerSecond, CancellationToken cancellationToken)
    {
        var outputFps = Math.Clamp(framesPerSecond, RecordingFormat.MIN_FPS, RecordingFormat.MAX_FPS);
        using var reader = RecordingReader.OpenFile(nxrecPath);
        if (reader.FrameCount == 0)
        {
            throw new InvalidOperationException("That recording has no frames to export.");
        }

        // H.264 in yuv420p needs even dimensions; pad by one pixel rather than refuse.
        ProcessStartInfo start = new(ffmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[]
                 {
                     "-y", "-loglevel", "error",
                     "-f", "rawvideo", "-pix_fmt", "bgra",
                     "-s", string.Create(CultureInfo.InvariantCulture, $"{reader.Width}x{reader.Height}"),
                     "-r", outputFps.ToString(CultureInfo.InvariantCulture),
                     "-i", "pipe:0",
                     "-c:v", "libx264", "-preset", "veryfast", "-crf", CRF_QUALITY.ToString(CultureInfo.InvariantCulture),
                     "-vf", "pad=ceil(iw/2)*2:ceil(ih/2)*2",
                     "-pix_fmt", "yuv420p", "-movflags", "+faststart",
                     mp4Path
                 })
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg could not be started.");
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);

        try
        {
            await using var stdin = process.StandardInput.BaseStream;
            var interval = RecordingFormat.GetFrameIntervalMs(outputFps);
            var packed = new byte[reader.Width * reader.Height * BYTES_PER_PIXEL];
            var frameIndex = -1;

            for (var elapsed = 0; elapsed <= reader.DurationMs; elapsed += interval)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var wanted = reader.FindFrameIndexAt(elapsed);
                if (wanted != frameIndex)
                {
                    frameIndex = wanted;
                    using var decoded = codec.Decode(reader.ReadFramePayload(frameIndex));
                    PackRows(decoded, reader.Width, reader.Height, packed);
                }

                await stdin.WriteAsync(packed, cancellationToken);
            }
        }
        catch (IOException) when (process.HasExited)
        {
            // ffmpeg closed the pipe first; its stderr, below, says why.
        }

        await process.WaitForExitAsync(cancellationToken);
        var stderr = await stderrTask;
        await stdoutTask;

        if (process.ExitCode != 0)
        {
            var tail = stderr.Length > STDERR_TAIL_CHARS ? stderr.Substring(stderr.Length - STDERR_TAIL_CHARS) : stderr;
            log.Error($"Mp4Exporter - ffmpeg failed. ExitCode={process.ExitCode} Stderr={tail}");
            throw new InvalidOperationException($"ffmpeg could not write the MP4: {tail.Trim()}");
        }

        log.Info($"Mp4Exporter - exported - Frames={reader.FrameCount} Output={Path.GetFileName(mp4Path)}");
    }

    /// <summary>Copies the decoded rows into a tightly packed buffer of the recording's size.</summary>
    private static void PackRows(DecodedImage decoded, int width, int height, byte[] packed)
    {
        var rowBytes = Math.Min(decoded.Width, width) * BYTES_PER_PIXEL;
        var rows = Math.Min(decoded.Height, height);

        // Only a smaller frame leaves stale pixels behind; a full-size one overwrites every row.
        if (decoded.Width < width || decoded.Height < height)
        {
            Array.Clear(packed);
        }

        for (var row = 0; row < rows; row++)
        {
            Buffer.BlockCopy(decoded.Bgra, row * decoded.Stride, packed, row * width * BYTES_PER_PIXEL, rowBytes);
        }
    }
}
