using System.Globalization;
using NotPad.Core.Capture;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Storage;

namespace NotPad.Core.Services;

/// <summary>Runs every native capture operation on a worker thread and hands back plain data.</summary>
/// <remarks>
/// Each method creates, uses and disposes its own <c>IScreenCapture</c> inside one <c>Task.Run</c>, so every native
/// handle stays on one thread. A recording session opens its own capture object on its own thread; no handle is shared.
/// </remarks>
internal sealed class CaptureService(
    IScreenCaptureFactory captureFactory,
    IImageCodec codec,
    IAttachmentFileStore fileStore,
    IAppPaths paths,
    FfmpegCapabilities capabilities,
    ILogSink log) : ICaptureService
{
    /// <summary>JPEG quality for app-window recordings: mostly text, mostly still, so sharp edges are worth the bytes.</summary>
    internal const int APP_WINDOW_JPEG_QUALITY = 90;

    public Task WarmUpRecordingAsync(CancellationToken cancellationToken = default) => Task.Run(
        async () =>
        {
            var ffmpeg = Mp4Exporter.FindFfmpeg();
            if (!FfmpegRecordingSession.IsAvailable(ffmpeg))
            {
                return;
            }

            try
            {
                await capabilities.WarmUpAsync(ffmpeg!, includeMicrophone: OperatingSystem.IsWindows(), cancellationToken);
            }
            catch (Exception exception)
            {
                // Background task boundary: nothing awaits this, so an escape would be unobserved.
                log.Error("CaptureService - Recording probes could not be warmed up; the first recording will probe instead.", exception);
            }
        },
        cancellationToken);

    public Task<CaptureSupport> GetSupportAsync(CancellationToken cancellationToken = default) =>
        Task.Run(
            () =>
            {
                using var capture = captureFactory.Create();

                return capture.IsSupported
                    ? new CaptureSupport(true, null, capture.IsLikelyXWayland)
                    : new CaptureSupport(false, capture.UnsupportedReason ?? CaptureSupport.Unavailable.Reason, false);
            },
            cancellationToken);

    public async Task<IReadOnlyList<string>> GetMicrophonesAsync(CancellationToken cancellationToken = default)
    {
        var ffmpeg = Mp4Exporter.FindFfmpeg();
        return FfmpegRecordingSession.IsAvailable(ffmpeg)
            ? await capabilities.ListMicrophonesAsync(ffmpeg!, cancellationToken)
            : [];
    }

    public Task<IReadOnlyList<CaptureDisplay>> GetDisplaysAsync(CancellationToken cancellationToken = default) =>
        Task.Run(
            () =>
            {
                using var capture = captureFactory.Create();
                return capture.IsSupported ? capture.GetDisplays() : [];
            },
            cancellationToken);

    public async Task<ScreenshotResult> CaptureScreenshotAsync(
        CaptureRequest request, CancellationToken cancellationToken = default)
    {
        var delaySeconds = Math.Clamp(request.DelaySeconds, 0, AppConstants.MAX_CAPTURE_DELAY_SECONDS);

        if (delaySeconds > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
        }

        return await Task.Run(
            () =>
            {
                using var capture = captureFactory.Create();

                if (!capture.IsSupported)
                {
                    throw new ScreenCaptureUnsupportedException(
                        capture.UnsupportedReason ?? CaptureSupport.Unavailable.Reason!);
                }

                var region = ResolveRegion(capture, request.DisplayId, request.Region);

                using var frame = capture.Capture(region);

                // Lossless, and deliberately not downscaled. A screenshot of a rendering bug must
                // not acquire compression artefacts that look like the bug being reported.
                var png = codec.EncodePng(frame.ReadOnlySpan, frame.Width, frame.Height, frame.Stride, maxLongEdge: 0);

                return new ScreenshotResult(png, frame.Width, frame.Height);
            },
            cancellationToken);
    }

    public async Task<IRecordingSession> StartRecordingAsync(
        Guid noteId, RecordingOptions options, CaptureRequest request, CancellationToken cancellationToken = default)
    {
        var delaySeconds = Math.Clamp(request.DelaySeconds, 0, AppConstants.MAX_CAPTURE_DELAY_SECONDS);

        if (delaySeconds > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
        }

        var (region, displays) = await Task.Run(
            () =>
            {
                using var capture = captureFactory.Create(CaptureIntent.Recording);

                if (!capture.IsSupported)
                {
                    throw new ScreenCaptureUnsupportedException(
                        capture.UnsupportedReason ?? CaptureSupport.Unavailable.Reason!);
                }

                return (ResolveRegion(capture, options.DisplayId ?? request.DisplayId, request.Region), capture.GetDisplays());
            },
            cancellationToken);

        // ffmpeg's own grabber whenever it is installed and can see this screen: the cursor, the
        // microphone, a hardware encoder and an MP4 straight away. The frame loop is the fallback.
        var ffmpeg = Mp4Exporter.FindFfmpeg();
        if (FfmpegRecordingSession.IsAvailable(ffmpeg))
        {
            var id = Guid.NewGuid();
            var mp4Name = FileNameSanitizer.CreateStoredName(id, AppConstants.MP4_EXTENSION);
            Directory.CreateDirectory(paths.TempDirectory);
            var outputPath = Path.Combine(paths.TempDirectory, mp4Name);

            var ffmpegSession = await Task.Run(
                () => FfmpegRecordingSession.StartAsync(
                    ffmpeg!, capabilities, fileStore, outputPath, mp4Name, region, displays, options, log, cancellationToken),
                cancellationToken);
            log.Info($"CaptureService - recording started (ffmpeg) - NoteId={noteId} FileName={mp4Name} Ffmpeg={ffmpeg}");
            return ffmpegSession;
        }

        var fileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.RECORDING_EXTENSION);
        var staging = fileStore.BeginWrite(fileName);

        try
        {
            var session = RecordingSession.Start(captureFactory, codec, staging, options, region, log);

            log.Info(
                $"CaptureService - recording started - NoteId={noteId} FileName={fileName} "
                + $"Region={region.Width.ToString(CultureInfo.InvariantCulture)}x{region.Height.ToString(CultureInfo.InvariantCulture)} "
                + $"Fps={options.FramesPerSecond.ToString(CultureInfo.InvariantCulture)}");

            return session;
        }
        catch
        {
            // The session never took ownership of the staging write, so this method still owns it
            // and must not leave a zero-byte .part file behind.
            await staging.DisposeAsync();
            throw;
        }
    }

    public async Task<IRecordingSession> StartAppWindowRecordingAsync(
        Guid noteId,
        RecordingOptions options,
        int delaySeconds,
        IScreenCaptureFactory windowCapture,
        CancellationToken cancellationToken = default)
    {
        var delay = Math.Clamp(delaySeconds, 0, AppConstants.MAX_CAPTURE_DELAY_SECONDS);
        if (delay > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken);
        }

        var region = await Task.Run(
            () =>
            {
                using var capture = windowCapture.Create(CaptureIntent.Recording);
                if (!capture.IsSupported)
                {
                    throw new ScreenCaptureUnsupportedException(capture.UnsupportedReason ?? CaptureSupport.Unavailable.Reason!);
                }

                return capture.GetVirtualScreenBounds();
            },
            cancellationToken);

        var fileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.RECORDING_EXTENSION);
        var staging = fileStore.BeginWrite(fileName);

        try
        {
            // The frame loop, never ffmpeg: ffmpeg can only grab the screen, and this must not see anything but NotPad.
            var session = RecordingSession.Start(windowCapture, codec, staging, options with { Codec = RecordingCodec.Jpeg, JpegQuality = APP_WINDOW_JPEG_QUALITY }, region, log);

            log.Info(
                $"CaptureService - app window recording started - NoteId={noteId} FileName={fileName} "
                + $"Frame={region.Width.ToString(CultureInfo.InvariantCulture)}x{region.Height.ToString(CultureInfo.InvariantCulture)} "
                + $"Fps={options.FramesPerSecond.ToString(CultureInfo.InvariantCulture)}");

            return session;
        }
        catch
        {
            await staging.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// The bounds of the chosen display, or the whole virtual screen when none was chosen or the
    /// chosen one has since been unplugged.
    /// </summary>
    /// <remarks>
    /// Falling back rather than failing is deliberate: the display id is persisted between runs,
    /// and a laptop that was docked yesterday should still take a screenshot today rather than
    /// refusing because a monitor is missing.
    /// </remarks>
    private static CaptureRegion ResolveRegion(IScreenCapture capture, string? displayId, CaptureRegion? requested)
    {
        var virtualScreen = capture.GetVirtualScreenBounds();

        // A user-drawn rectangle wins over the display choice; clipped to what actually exists.
        if (requested is { IsEmpty: false } wanted)
        {
            var clipped = wanted.Intersect(virtualScreen);
            if (!clipped.IsEmpty)
            {
                return clipped;
            }
        }

        if (string.IsNullOrEmpty(displayId))
        {
            return virtualScreen;
        }

        foreach (var display in capture.GetDisplays())
        {
            if (string.Equals(display.Id, displayId, StringComparison.Ordinal) && !display.Bounds.IsEmpty)
            {
                return display.Bounds;
            }
        }

        return virtualScreen;
    }
}
