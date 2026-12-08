using NotPad.Core.Capture;
using NotPad.Core.Recording;

namespace NotPad.Core.Services;

/// <summary>Whether this session can be captured, and why not if it cannot.</summary>
internal sealed record CaptureSupport(bool IsSupported, string? Reason, bool IsLikelyXWayland)
{
    public static readonly CaptureSupport Unavailable =
        new(false, "Screen capture is not available in this session.", false);
}

/// <summary>A finished screenshot: PNG bytes plus the dimensions, so nothing has to decode them again.</summary>
internal sealed record ScreenshotResult(byte[] PngBytes, int Width, int Height);

/// <summary>The Capture menu's settings, as they stood when the user pressed the shortcut.</summary>
/// <remarks>
/// <see cref="HideMainWindow"/> is honoured by the UI, not by the capture service: only the UI
/// owns a window it can minimise. It travels here so that the whole request is one object the
/// caller can persist and replay, rather than two parameters that can drift apart.
/// </remarks>
internal sealed record CaptureRequest
{
    /// <summary>The display to capture, or null for the whole virtual screen.</summary>
    public string? DisplayId { get; init; }

    public int DelaySeconds { get; init; }

    public bool HideMainWindow { get; init; } = true;

    /// <summary>A screen-pixel rectangle to crop to, or null for the whole display or screen.</summary>
    public Capture.CaptureRegion? Region { get; init; }
}

/// <summary>The bridge between the UI and the native capture and recording machinery.</summary>
/// <remarks>
/// Native work runs on a worker thread because capture objects are thread-affine, which is also why no live
/// <c>IScreenCapture</c> is handed back.
/// </remarks>
internal interface ICaptureService
{
    /// <summary>Whether capture works here. Never throws; a failure is the answer, not an exception.</summary>
    public Task<CaptureSupport> GetSupportAsync(CancellationToken cancellationToken = default);

    /// <summary>The monitors, for the Capture &gt; Display submenu. Empty when capture is unsupported.</summary>
    public Task<IReadOnlyList<CaptureDisplay>> GetDisplaysAsync(CancellationToken cancellationToken = default);

    /// <summary>The microphones a recording can use, by device name. Empty when none can be listed.</summary>
    public Task<IReadOnlyList<string>> GetMicrophonesAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>Takes one lossless PNG screenshot, after honouring the request's delay.</summary>
    /// <exception cref="ScreenCaptureUnsupportedException">Capture is not available in this session.</exception>
    public Task<ScreenshotResult> CaptureScreenshotAsync(CaptureRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs the recorder's ffmpeg probes in the background so the first Record click does not.
    /// Never faults; a failure is logged and the first recording probes instead.
    /// </summary>
    public Task WarmUpRecordingAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates the staging file, starts both worker threads and returns immediately.</summary>
    /// <remarks>The caller owns the returned session and must stop or abort it.</remarks>
    public Task<IRecordingSession> StartRecordingAsync(
        Guid noteId, RecordingOptions options, CaptureRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records only what <paramref name="windowCapture"/> draws (NotPad's own windows), after honouring the delay,
    /// into an <c>.nxrec</c> with the in-process frame loop.
    /// </summary>
    /// <remarks>
    /// Nothing outside the app is ever read, so this works where screen capture is refused (Wayland without a portal,
    /// a locked-down desktop, a headless session). The caller owns the returned session and must stop or abort it.
    /// </remarks>
    public Task<IRecordingSession> StartAppWindowRecordingAsync(
        Guid noteId,
        RecordingOptions options,
        int delaySeconds,
        IScreenCaptureFactory windowCapture,
        CancellationToken cancellationToken = default) =>
        Task.FromException<IRecordingSession>(new NotSupportedException("This capture service cannot record NotPad's window."));
}
