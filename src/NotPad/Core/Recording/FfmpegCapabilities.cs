using System.Text;
using System.Text.RegularExpressions;

namespace NotPad.Core.Recording;

/// <summary>What this machine's ffmpeg can do for a recording, probed once in the background and shared.</summary>
/// <remarks>
/// <para>
/// <b>Why pre-warmed.</b> The encoder probe makes each hardware encoder encode one frame, which
/// costs about 3 s on a machine with NVENC, and it used to run inside the first Record click,
/// on the UI thread. <see cref="WarmUpAsync"/> runs the probes at startup; a start arriving while
/// they are in flight awaits the same tasks rather than starting its own.
/// </para>
/// <para>
/// <b>Why failures are not cached for good.</b> The old static cache kept whatever the first
/// probe found for the life of the process, so a driver hiccup at the first recording meant
/// x264 (and a shrunken, 30 fps video) until restart. Here a faulted or failed probe is retried on
/// the next call, a software fallback is trusted for <see cref="FALLBACK_RETRY_MS"/>, and a
/// recording that dies with an encoder error calls <see cref="InvalidateEncoder"/>. Successful
/// hardware results stay for the process. A disk cache keyed by driver version was rejected:
/// pre-warming already takes the probe off the user's path, and a disk cache adds an invalidation
/// problem for no remaining benefit.
/// </para>
/// <para>
/// Never throws for a failed probe: the answer is the fallback (x264, no filters, no microphone).
/// <see cref="OperationCanceledException"/> comes only from the caller's own token, which cancels
/// the caller's wait, never the shared probe.
/// </para>
/// </remarks>
internal sealed partial class FfmpegCapabilities(ILogSink log, TimeProvider time)
{
    /// <summary>A software (x264) result is trusted for this long, then hardware is probed again.</summary>
    private const int FALLBACK_RETRY_MS = 5 * 60_000;
    private const int LISTING_TIMEOUT_MS = 10_000;

    /// <summary>A one-frame encode; a driver that takes longer than this is not one to record with.</summary>
    private const int ENCODE_PROBE_TIMEOUT_MS = 15_000;
    private const int PACTL_TIMEOUT_MS = 3_000;

    /// <summary>The dshow device list is printed on stderr and can run to a few KB per device.</summary>
    private const int LISTING_STDERR_CHARS = 64 * 1024;
    private const int PROBE_FPS = 30;
    private const int MILLISECONDS_PER_SECOND = 1_000;
    private const string PACTL = "pactl";

    private static readonly string[] _hardwareEncoders =
    [
        FfmpegArgumentsBuilder.H264_NVENC, FfmpegArgumentsBuilder.H264_AMF, FfmpegArgumentsBuilder.H264_QSV, FfmpegArgumentsBuilder.H264_MF
    ];

    private readonly Lock _gate = new();
    private Task<string>? _encoder;
    private long _encoderRetryAt;
    private string? _encoderChosen;
    private Task<FfmpegFilterSupport>? _filters;
    private long _filtersRetryAt;
    private Task<string?>? _microphone;
    private long _microphoneRetryAt;
    private Task<bool>? _pulse;
    private long _pulseRetryAt;

    /// <summary>Runs every probe a recording will need, so the first Record click does not.</summary>
    public async Task WarmUpAsync(string ffmpegPath, bool includeMicrophone, CancellationToken cancellationToken)
    {
        List<Task> probes = [GetEncoderAsync(ffmpegPath, cancellationToken), GetFiltersAsync(ffmpegPath, cancellationToken)];
        if (includeMicrophone && OperatingSystem.IsWindows())
        {
            probes.Add(GetMicrophoneAsync(ffmpegPath, cancellationToken));
        }

        if (OperatingSystem.IsLinux())
        {
            probes.Add(SupportsPulseAsync(ffmpegPath, cancellationToken));
        }

        await Task.WhenAll(probes);
    }

    /// <summary>The first hardware H.264 encoder that can actually encode a frame here, else <c>libx264</c>.</summary>
    /// <remarks>
    /// Being listed is not enough: a build can carry NVENC while the installed driver is too old to
    /// open it, and that only shows when the encoder starts. So each candidate encodes one
    /// 256x256 frame (NVENC refuses anything smaller, which once wrote off a working GPU).
    /// </remarks>
    public Task<string> GetEncoderAsync(string ffmpegPath, CancellationToken cancellationToken) =>
        GetOrStart(ref _encoder, ref _encoderRetryAt, () => ProbeEncoderAsync(ffmpegPath)).WaitAsync(cancellationToken);

    public Task<FfmpegFilterSupport> GetFiltersAsync(string ffmpegPath, CancellationToken cancellationToken) =>
        GetOrStart(ref _filters, ref _filtersRetryAt, () => ProbeFiltersAsync(ffmpegPath)).WaitAsync(cancellationToken);

    /// <summary>The first dshow audio device's name, or null when there is none (Windows only).</summary>
    public Task<string?> GetMicrophoneAsync(string ffmpegPath, CancellationToken cancellationToken) =>
        GetOrStart(ref _microphone, ref _microphoneRetryAt, () => ProbeMicrophoneAsync(ffmpegPath)).WaitAsync(cancellationToken);

    /// <summary>Whether this ffmpeg was built with the PulseAudio input.</summary>
    public Task<bool> SupportsPulseAsync(string ffmpegPath, CancellationToken cancellationToken) =>
        GetOrStart(ref _pulse, ref _pulseRetryAt, () => ProbePulseAsync(ffmpegPath)).WaitAsync(cancellationToken);

    /// <summary>The default PulseAudio sink's name, or null. Not cached: the user switches outputs.</summary>
    public async Task<string?> GetDefaultPulseSinkAsync(CancellationToken cancellationToken)
    {
        using MemoryStream output = new();
        try
        {
            var run = await FfmpegProcess.RunAsync(PACTL, ["get-default-sink"], TimeSpan.FromMilliseconds(PACTL_TIMEOUT_MS), output, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var sink = Encoding.UTF8.GetString(output.ToArray()).Trim();
            if (!run.Succeeded || sink.Length == 0 || sink.Contains(' ', StringComparison.Ordinal))
            {
                log.Warn($"FfmpegCapabilities - no default PulseAudio sink. ExitCode={run.ExitCode} TimedOut={run.TimedOut}");
                return null;
            }

            return sink;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Warn($"FfmpegCapabilities - pactl unavailable. Error={exception.Message}");
            return null;
        }
    }

    /// <summary>A dshow error ended a recording: the device list is looked at again next time.</summary>
    public void InvalidateMicrophone()
    {
        lock (_gate)
        {
            _microphone = null;
        }
    }

    /// <summary>A recording died with an error from <paramref name="encoder"/>: the next start probes again.</summary>
    public void InvalidateEncoder(string encoder)
    {
        lock (_gate)
        {
            if (string.Equals(_encoderChosen, encoder, StringComparison.Ordinal))
            {
                _encoder = null;
                _encoderChosen = null;
                log.Warn($"FfmpegCapabilities - encoder invalidated after a failure; the next recording probes again. Encoder={encoder}");
            }
        }
    }

    /// <summary>The in-flight or cached probe, or a new one when there is none, it failed, or its result has expired.</summary>
    private Task<T> GetOrStart<T>(ref Task<T>? slot, ref long retryAt, Func<Task<T>> probe)
    {
        lock (_gate)
        {
            if (slot == null || slot.IsFaulted || slot.IsCanceled || (slot.IsCompleted && time.GetTimestamp() >= retryAt))
            {
                retryAt = long.MaxValue;
                slot = Task.Run(probe, CancellationToken.None);
            }

            return slot;
        }
    }

    private async Task<string> ProbeEncoderAsync(string ffmpegPath)
    {
        var (listed, listing) = await RunListingAsync(ffmpegPath, ["-hide_banner", "-encoders"]);
        if (listed)
        {
            foreach (var candidate in _hardwareEncoders)
            {
                if (listing.Contains(" " + candidate + " ", StringComparison.Ordinal) && await TryEncodeOneFrameAsync(ffmpegPath, candidate))
                {
                    Complete(ref _encoderRetryAt, long.MaxValue, () => _encoderChosen = candidate);
                    log.Info($"FfmpegCapabilities - encoder chosen - {candidate}");
                    return candidate;
                }
            }
        }

        Complete(ref _encoderRetryAt, listed ? After(FALLBACK_RETRY_MS) : 0, () => _encoderChosen = FfmpegArgumentsBuilder.LIBX264);
        log.Info($"FfmpegCapabilities - encoder chosen - libx264 (no working hardware encoder) Listed={listed}");
        return FfmpegArgumentsBuilder.LIBX264;
    }

    private async Task<bool> TryEncodeOneFrameAsync(string ffmpegPath, string encoder)
    {
        List<string> arguments = ["-f", "lavfi", "-i", "color=c=black:s=256x256:r=1", "-frames:v", "1", "-c:v", encoder];
        arguments.AddRange(FfmpegArgumentsBuilder.EncoderTuning(encoder, PROBE_FPS));
        arguments.AddRange(["-pix_fmt", FfmpegArgumentsBuilder.PixelFormat(encoder), "-f", "null", "-"]);

        try
        {
            var run = await FfmpegProcess.RunAsync(
                ffmpegPath, FfmpegProcess.Quiet([.. arguments]), TimeSpan.FromMilliseconds(ENCODE_PROBE_TIMEOUT_MS), null, CancellationToken.None);
            if (!run.Succeeded)
            {
                log.Warn($"FfmpegCapabilities - {encoder} is listed but cannot encode here. ExitCode={run.ExitCode} TimedOut={run.TimedOut} Stderr={run.StderrTail.Trim()}");
            }

            return run.Succeeded;
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Warn($"FfmpegCapabilities - probe of {encoder} failed. Error={exception.Message}");
            return false;
        }
    }

    private async Task<FfmpegFilterSupport> ProbeFiltersAsync(string ffmpegPath)
    {
        var (listed, listing) = await RunListingAsync(ffmpegPath, ["-hide_banner", "-filters"]);
        FfmpegFilterSupport support = new(
            listing.Contains(" ddagrab ", StringComparison.Ordinal), listing.Contains(" scale_d3d11 ", StringComparison.Ordinal));
        Complete(ref _filtersRetryAt, listed ? long.MaxValue : 0, null);
        log.Info($"FfmpegCapabilities - filters - DesktopDuplication={support.DesktopDuplication} D3d11Scale={support.D3d11Scale} Listed={listed}");
        return support;
    }

    private async Task<string?> ProbeMicrophoneAsync(string ffmpegPath)
    {
        var (listed, listing) = await RunListingAsync(ffmpegPath, ["-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"]);
        var match = DshowAudioDevice().Match(listing);
        var name = match.Success ? match.Groups["name"].Value : null;

        // No device is retried later too: a headset plugged in after startup should be found.
        Complete(ref _microphoneRetryAt, !listed ? 0 : name == null ? After(FALLBACK_RETRY_MS) : long.MaxValue, null);
        log.Info($"FfmpegCapabilities - microphone - {name ?? "(none found)"} Listed={listed}");
        return name;
    }

    /// <summary>Every dshow audio device's name, for the Settings microphone list (Windows only). Not cached.</summary>
    public async Task<IReadOnlyList<string>> ListMicrophonesAsync(string ffmpegPath, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var (_, listing) = await RunListingAsync(ffmpegPath, ["-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy"]);
        cancellationToken.ThrowIfCancellationRequested();
        return DshowAudioDevice().Matches(listing).Select(match => match.Groups["name"].Value).Distinct(StringComparer.Ordinal).ToList();
    }

    private async Task<bool> ProbePulseAsync(string ffmpegPath)
    {
        var (listed, listing) = await RunListingAsync(ffmpegPath, ["-hide_banner", "-devices"]);
        var supported = listing.Contains(" pulse ", StringComparison.Ordinal);
        Complete(ref _pulseRetryAt, listed ? long.MaxValue : 0, null);
        log.Info($"FfmpegCapabilities - audio input - Pulse={supported} Listed={listed}");
        return supported;
    }

    /// <summary>Everything a listing printed on either stream; not listed when ffmpeg could not run or printed nothing.</summary>
    private async Task<(bool Listed, string Text)> RunListingAsync(string ffmpegPath, IReadOnlyList<string> arguments)
    {
        using MemoryStream output = new();
        try
        {
            var run = await FfmpegProcess.RunAsync(
                ffmpegPath, arguments, TimeSpan.FromMilliseconds(LISTING_TIMEOUT_MS), output, LISTING_STDERR_CHARS, CancellationToken.None);
            var text = Encoding.UTF8.GetString(output.ToArray()) + Environment.NewLine + run.StderrTail;
            var listed = !run.TimedOut && text.Trim().Length > 0;
            if (!listed)
            {
                log.Warn($"FfmpegCapabilities - listing failed. Arguments={string.Join(' ', arguments)} ExitCode={run.ExitCode} TimedOut={run.TimedOut}");
            }

            return (listed, text);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            log.Warn($"FfmpegCapabilities - listing could not run. Error={exception.Message}");
            return (false, string.Empty);
        }
    }

    private void Complete(ref long retryAt, long value, Action? alsoUnderLock)
    {
        lock (_gate)
        {
            retryAt = value;
            alsoUnderLock?.Invoke();
        }
    }

    private long After(int milliseconds) => time.GetTimestamp() + (milliseconds * time.TimestampFrequency / MILLISECONDS_PER_SECOND);

    [GeneratedRegex(@"""(?<name>[^""]+)""\s*\(audio\)", RegexOptions.CultureInvariant)]
    private static partial Regex DshowAudioDevice();
}
