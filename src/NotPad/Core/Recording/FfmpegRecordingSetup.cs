using System.Runtime.InteropServices;
using NotPad.Core.Capture;
using NotPad.Core.Capture.Windows;

namespace NotPad.Core.Recording;

/// <summary>Every decision behind an ffmpeg screen recording, made before the process starts.</summary>
/// <remarks>
/// <para>
/// Kept apart from <see cref="FfmpegRecordingSession"/>, which only starts, watches and stops the process: the display
/// match, grabber (Desktop Duplication when one DXGI output shows the region), encoder, software-size budget, GPU-frame
/// path, microphone and system-audio inputs are all decided here, and the command line itself is the builder's job.
/// </para>
/// <para>
/// Call inside <c>Task.Run</c>: the probes may still be running, and WASAPI start blocks. When this returns, the
/// caller owns <see cref="PreparedRecording.AudioSource"/> and must dispose it, including when starting ffmpeg fails.
/// </para>
/// </remarks>
internal static class FfmpegRecordingSetup
{
    private const string DEFAULT_X11_DISPLAY = ":0";
    private const string X11_DISPLAY_VARIABLE = "DISPLAY";

    /// <summary>
    /// Off, though the bundled build lists <c>scale_d3d11</c>: measured on ffmpeg 9.0.1, it cannot
    /// create its output texture from <c>ddagrab</c> frames in either BGRA or NV12 (0x80070057), so
    /// the graph fails to configure and the recording never starts. The CPU scale after
    /// <c>hwdownload</c> works and is kept until a build where the GPU path does.
    /// </summary>
    private const bool USE_D3D11_SCALE = false;

    public static async Task<PreparedRecording> PrepareAsync(
        string ffmpegPath,
        FfmpegCapabilities capabilities,
        string outputPath,
        CaptureRegion region,
        IReadOnlyList<CaptureDisplay> displays,
        RecordingOptions options,
        ILogSink log,
        CancellationToken cancellationToken)
    {
        var probedEncoder = await capabilities.GetEncoderAsync(ffmpegPath, cancellationToken);
        var filters = await capabilities.GetFiltersAsync(ffmpegPath, cancellationToken);

        var display = FindContainingDisplay(region, displays);
        var normalized = FfmpegArgumentsBuilder.NormalizeRegion(region, display?.Bounds ?? Union(displays, region));

        var grabber = OperatingSystem.IsWindows() ? VideoGrabber.Gdi : VideoGrabber.X11;
        DxgiOutput? output = null;
        if (OperatingSystem.IsWindows() && filters.DesktopDuplication)
        {
            output = display == null ? null : DxgiOutputLocator.Match(DxgiOutputLocator.Enumerate(log), display.Value, normalized);
            if (output != null)
            {
                grabber = VideoGrabber.DesktopDuplication;
            }
            else
            {
                log.Warn(
                    $"FfmpegRecordingSetup - no single DXGI output shows the region, so the CPU grabber is used. "
                    + $"Region={normalized.X},{normalized.Y} {normalized.Width}x{normalized.Height} "
                    + $"Displays={string.Join(';', displays.Select(item => $"{item.Id}@{item.Bounds.X},{item.Bounds.Y} {item.Bounds.Width}x{item.Bounds.Height}"))}");
            }
        }

        var encoder = FfmpegArgumentsBuilder.ChooseEncoderForRegion(probedEncoder, normalized);
        var fps = FfmpegArgumentsBuilder.EffectiveFramesPerSecond(encoder, options.FramesPerSecond);

        // A software encoder gets a size it can actually sustain at this frame rate; a hardware
        // one gets the region as drawn. The attachment records the encoded size.
        var encoded = encoder == FfmpegArgumentsBuilder.LIBX264 ? FfmpegArgumentsBuilder.FitToSoftwareBudget(normalized, fps) : normalized;
        if (encoded != normalized)
        {
            log.Warn(
                $"FfmpegRecordingSetup - no hardware encoder, so the capture is encoded at {encoded.Width}x{encoded.Height} "
                + $"instead of {normalized.Width}x{normalized.Height} to hold {fps} fps. A current GPU driver restores full size.");
        }

        var gpuFrames = grabber == VideoGrabber.DesktopDuplication && FfmpegArgumentsBuilder.CanEncodeGpuFrames(encoder, output);

        List<AudioInput> audio = [];
        if (options.RecordMicrophone)
        {
            var microphone = await GetMicrophoneInputAsync(ffmpegPath, capabilities, options.MicrophoneDevice, cancellationToken);
            if (microphone != null)
            {
                audio.Add(microphone);
            }
        }

        string? pulseSource = null;
        IDisposable? audioSource = null;
        if (options.RecordSystemAudio)
        {
            var (system, source, pulse) = await StartSystemAudioAsync(ffmpegPath, capabilities, log, cancellationToken);
            audioSource = source;
            pulseSource = pulse;
            if (system != null)
            {
                audio.Add(system);
            }
        }

        FfmpegRecordingPlan plan = new(
            encoder,
            options.FramesPerSecond,
            normalized,
            encoded,
            grabber,
            output,
            gpuFrames,
            USE_D3D11_SCALE,
            audio,
            Environment.GetEnvironmentVariable(X11_DISPLAY_VARIABLE) ?? DEFAULT_X11_DISPLAY,
            outputPath);
        return new PreparedRecording(plan, audioSource, pulseSource, filters);
    }

    private static async Task<AudioInput?> GetMicrophoneInputAsync(
        string ffmpegPath, FfmpegCapabilities capabilities, string? chosenDevice, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var name = string.IsNullOrEmpty(chosenDevice) ? await capabilities.GetMicrophoneAsync(ffmpegPath, cancellationToken) : chosenDevice;
            return name == null ? null : new AudioInput(AudioInputKind.Microphone, FfmpegArgumentsBuilder.DshowMicrophone(name));
        }

        var pulse = await capabilities.SupportsPulseAsync(ffmpegPath, cancellationToken);
        return new AudioInput(AudioInputKind.Microphone, pulse ? ["-f", "pulse", "-i", "default"] : ["-f", "alsa", "-i", "default"]);
    }

    /// <summary>The system-audio input for this platform, starting the Windows loopback when needed.</summary>
    private static async Task<(AudioInput? Input, IDisposable? Source, string? PulseSource)> StartSystemAudioAsync(
        string ffmpegPath, FfmpegCapabilities capabilities, ILogSink log, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var loopback = Windows.WasapiLoopbackSource.Start(log);
                return (new AudioInput(AudioInputKind.SystemAudio, loopback.FfmpegInput), loopback, null);
            }
            catch (Exception exception) when (exception is InvalidOperationException or NotSupportedException or COMException or NAudio.MmException)
            {
                // The capture still starts, just without the system track; the reason is logged
                // and the panel says so.
                log.Warn($"FfmpegRecordingSetup - system audio unavailable. Error={exception.Message}");
                return (null, null, null);
            }
        }

        // PulseAudio (and PipeWire's Pulse front) exposes every sink as a "<sink>.monitor" source.
        var sink = await capabilities.GetDefaultPulseSinkAsync(cancellationToken);
        if (sink == null)
        {
            log.Warn("FfmpegRecordingSetup - system audio unavailable: no default PulseAudio sink.");
            return (null, null, null);
        }

        if (await capabilities.SupportsPulseAsync(ffmpegPath, cancellationToken))
        {
            return (new AudioInput(AudioInputKind.SystemAudio, ["-f", "pulse", "-i", sink + ".monitor"]), null, null);
        }

        // The bundled static ffmpeg has no pulse input. ALSA's Pulse plugin ("pulse" device) still
        // reaches the daemon, and PULSE_SOURCE, set on the process, points it at the monitor.
        log.Info("FfmpegRecordingSetup - ffmpeg has no pulse input; capturing the sink monitor through ALSA.");
        return (new AudioInput(AudioInputKind.SystemAudio, ["-f", "alsa", "-i", "pulse"]), null, sink + ".monitor");
    }

    private static CaptureDisplay? FindContainingDisplay(CaptureRegion region, IReadOnlyList<CaptureDisplay> displays)
    {
        foreach (var display in displays)
        {
            var bounds = display.Bounds;
            if (region.X >= bounds.X && region.Y >= bounds.Y && region.Right <= bounds.Right && region.Bottom <= bounds.Bottom)
            {
                return display;
            }
        }

        return null;
    }

    private static CaptureRegion Union(IReadOnlyList<CaptureDisplay> displays, CaptureRegion fallback)
    {
        if (displays.Count == 0)
        {
            return fallback;
        }

        var left = displays.Min(display => display.Bounds.X);
        var top = displays.Min(display => display.Bounds.Y);
        var right = displays.Max(display => display.Bounds.Right);
        var bottom = displays.Max(display => display.Bounds.Bottom);
        return new CaptureRegion(left, top, right - left, bottom - top);
    }
}
