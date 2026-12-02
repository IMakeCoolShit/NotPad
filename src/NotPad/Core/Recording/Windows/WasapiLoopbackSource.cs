using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace NotPad.Core.Recording.Windows;

/// <summary>
/// What the computer is playing, as raw PCM on a named pipe that ffmpeg reads as one more input.
/// </summary>
/// <remarks>
/// <para>
/// ffmpeg has no loopback input on Windows, so the capture is done here through WASAPI and handed
/// over on <c>\\.\pipe\...</c>, which ffmpeg opens like a file. The format is whatever the output
/// device mixes at, typically 48 kHz stereo float, and is passed to ffmpeg verbatim.
/// </para>
/// <para>
/// <b>The pipe is fed by a <see cref="ClockLockedPcmWriter"/>, at wall-clock rate whatever the
/// device does.</b> WASAPI delivers nothing while nothing plays, and the old pad-after-quiet writer
/// fed ffmpeg a fraction of real time in that state; ffmpeg's muxer then throttled the video to
/// the audio's pace and the recording "got stuck". The writer owns the pipe on its own thread, so
/// capture callbacks only enqueue, and a pipe ffmpeg stops reading blocks nobody else.
/// </para>
/// <para>
/// A silent stream is still played on the captured endpoint (the same <see cref="MMDevice"/>, not
/// the console default, which can be a different device), so the loopback ticks at device rate
/// and real audio arrives in steady buffers.
/// </para>
/// <para>
/// <b>Losing the device does not end the recording.</b> Unplugging headphones or switching the
/// default output invalidates the capture client. A recovery thread reattaches to the new default
/// endpoint when its format matches; when it does not, or capture never started at all, the writer
/// keeps the system track going as silence and the video is unaffected.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WasapiLoopbackSource : IDisposable, IMMNotificationClient
{
    /// <summary>How often WASAPI hands over a buffer. Small, so the pipe sees audio in near real time.</summary>
    private const int CAPTURE_BUFFER_MS = 20;
    private const int PIPE_BUFFER_BYTES = 1 << 20;
    private const int SILENT_RENDER_LATENCY_MS = 100;
    private const string PIPE_PREFIX = "notpad-audio-";
    private const string WRITER_NAME = "loopback";
    private const int JOIN_TIMEOUT_MS = 2_000;

    /// <summary>A device switch settles within a second or two; trying more often only logs more failures.</summary>
    private const int REATTACH_RETRY_MS = 2_000;

    /// <summary>One minute of retries, then the system track stays silent for the rest of the recording.</summary>
    private const int REATTACH_MAX_ATTEMPTS = 30;

    /// <summary>The most gain the volume compensation will apply: -60 dB of attenuation undone, never more.</summary>
    private const float MAX_COMPENSATION_DB = 60f;
    private const int VOLUME_REFRESH_BUFFERS = 25;

    private readonly NamedPipeServerStream _pipe;
    private readonly ILogSink _log;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly AutoResetEvent _reattach = new(false);
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly Thread _connectThread;
    private Thread? _recoveryThread;
    private LoopbackCapture _capture;
    private MMDevice _device;
    private AudioEndpointVolume _endpointVolume;
    private WasapiOut? _silentRender;
    private ClockLockedPcmWriter? _writer;
    private float _compensation = 1f;
    private int _buffersSinceVolumeRead;
    private int _reattachments;
    private int _reattachFailures;
    private bool _notificationsRegistered;

    /// <summary>False once the current capture has been released, so a failed reattach cannot release it twice.</summary>
    private bool _captureOwned = true;
    private volatile bool _captureFailed;
    private volatile bool _disposed;

    private WasapiLoopbackSource(MMDevice device, LoopbackCapture capture, WasapiOut? silentRender, NamedPipeServerStream pipe, string pipeName, ILogSink log)
    {
        _device = device;
        _capture = capture;
        _endpointVolume = device.AudioEndpointVolume;
        _silentRender = silentRender;
        _pipe = pipe;
        _log = log;
        PipeName = pipeName;
        SampleRate = capture.WaveFormat.SampleRate;
        Channels = capture.WaveFormat.Channels;
        RefreshCompensation(log);

        _connectThread = new Thread(ConnectAndStream) { IsBackground = true, Name = "NotPad loopback connect" };
    }

    public string PipeName { get; }

    public int SampleRate { get; }

    public int Channels { get; }

    /// <summary>The writer's counters; zero until ffmpeg connects.</summary>
    public PcmWriterStats Stats => _writer?.Stats ?? new PcmWriterStats(0, 0, 0, 0, 0, SampleRate);

    /// <summary>True when the capture never started; the system track is then silence for its whole length.</summary>
    public bool CaptureFailed => _captureFailed;

    public int Reattachments => Volatile.Read(ref _reattachments);

    /// <summary>The ffmpeg input arguments that read this source.</summary>
    public string[] FfmpegInput =>
    [
        "-f", "f32le",
        "-ar", SampleRate.ToString(CultureInfo.InvariantCulture),
        "-ac", Channels.ToString(CultureInfo.InvariantCulture),
        "-i", @"\\.\pipe\" + PipeName
    ];

    public static WasapiLoopbackSource Start(ILogSink log)
    {
        var device = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        LoopbackCapture capture = new(device, CAPTURE_BUFFER_MS);
        var pipeName = PIPE_PREFIX + Guid.NewGuid().ToString("N");
        NamedPipeServerStream pipe = new(
            pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.None, inBufferSize: 0, outBufferSize: PIPE_BUFFER_BYTES);

        WasapiLoopbackSource source = new(device, capture, CreateSilentRender(device, capture.WaveFormat, log), pipe, pipeName, log);
        source._connectThread.Start();
        return source;
    }

    private static WasapiOut? CreateSilentRender(MMDevice device, WaveFormat format, ILogSink log)
    {
        WasapiOut? render = null;
        try
        {
            render = new WasapiOut(device, AudioClientShareMode.Shared, true, SILENT_RENDER_LATENCY_MS);
            render.Init(new SilenceProvider(format));
            return render;
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException or NAudio.MmException or ArgumentException)
        {
            log.Warn($"WasapiLoopbackSource - silent render stream unavailable; the writer fills silence instead. Error={exception.Message}");
            render?.Dispose();
            return null;
        }
    }

    /// <summary>Waits for ffmpeg on the pipe, then starts the writer and the capture. Runs on its own thread: WaitForConnection blocks.</summary>
    private void ConnectAndStream()
    {
        try
        {
            _pipe.WaitForConnection();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            if (!_disposed)
            {
                _log.Warn($"WasapiLoopbackSource - ffmpeg never connected. Error={exception.Message}");
            }

            return;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _writer = new ClockLockedPcmWriter(_pipe, SampleRate, Channels, TimeProvider.System, _log, WRITER_NAME);
            _writer.Start();
        }

        try
        {
            StartCapture();
            _log.Info($"WasapiLoopbackSource - streaming - Format={_capture.WaveFormat} SilentRender={_silentRender != null}");
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException or NAudio.MmException)
        {
            _captureFailed = true;
            _log.Error("WasapiLoopbackSource - capture could not start; the system track is recorded as silence.", exception);
        }

        try
        {
            _enumerator.RegisterEndpointNotificationCallback(this);
            _notificationsRegistered = true;
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or NotSupportedException)
        {
            _log.Warn($"WasapiLoopbackSource - device change notifications unavailable; a lost device is noticed by its capture stopping. Error={exception.Message}");
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _recoveryThread = new Thread(RecoveryLoop) { IsBackground = true, Name = "NotPad loopback recovery" };
            _recoveryThread.Start();
        }
    }

    private void StartCapture()
    {
        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
        _silentRender?.Play();
        _capture.StartRecording();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _disposed)
        {
            return;
        }

        var chunk = e.Buffer.AsSpan(0, e.BytesRecorded);

        // Loopback is what the endpoint outputs, after the master volume. Recording at the
        // user's listening level means a quiet recording for anyone with a loud amplifier and a
        // low slider, so the attenuation is undone here and the track comes out at source level.
        if (++_buffersSinceVolumeRead >= VOLUME_REFRESH_BUFFERS)
        {
            _buffersSinceVolumeRead = 0;
            RefreshCompensation(null);
        }

        if (_compensation != 1f)
        {
            ApplyGain(chunk, _compensation);
        }

        _writer?.Enqueue(chunk);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _log.Warn($"WasapiLoopbackSource - capture stopped on its own; reattaching. Error={e.Exception?.Message ?? "(none)"}");
        _reattach.Set();
    }

    void IMMNotificationClient.OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
    {
        if (flow == DataFlow.Render && role == Role.Multimedia && !_disposed)
        {
            _reattach.Set();
        }
    }

    void IMMNotificationClient.OnDeviceStateChanged(string deviceId, DeviceState newState)
    {
        if (newState != DeviceState.Active && !_disposed && string.Equals(deviceId, _device.ID, StringComparison.Ordinal))
        {
            _reattach.Set();
        }
    }

    void IMMNotificationClient.OnDeviceAdded(string pwstrDeviceId)
    {
    }

    void IMMNotificationClient.OnDeviceRemoved(string deviceId)
    {
    }

    void IMMNotificationClient.OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
    {
    }

    /// <summary>
    /// Does the reattach work the COM callbacks only signal: they arrive on the audio service's
    /// threads, which must never be blocked by device setup.
    /// </summary>
    private void RecoveryLoop()
    {
        try
        {
            WaitHandle[] handles = [_reattach, _shutdown.Token.WaitHandle];
            while (WaitHandle.WaitAny(handles) == 0)
            {
                for (var attempt = 1; attempt <= REATTACH_MAX_ATTEMPTS && !_shutdown.IsCancellationRequested; attempt++)
                {
                    var outcome = TryReattach();
                    if (outcome == true)
                    {
                        Interlocked.Increment(ref _reattachments);
                        break;
                    }

                    Interlocked.Increment(ref _reattachFailures);
                    if (outcome == null)
                    {
                        return;
                    }

                    _shutdown.Token.WaitHandle.WaitOne(REATTACH_RETRY_MS);
                }
            }
        }
        catch (Exception exception) when (exception is ObjectDisposedException or OperationCanceledException)
        {
            // Disposed mid-wait; the session is stopping.
        }
        catch (Exception exception)
        {
            // Last-resort boundary of a dedicated thread: an escape here would end the process.
            _log.Error("WasapiLoopbackSource - recovery failed; the system track continues as silence.", exception);
        }
    }

    /// <summary>True when reattached, false to retry, null when the new device can never be used (format changed).</summary>
    private bool? TryReattach()
    {
        DetachCapture();

        MMDevice device;
        LoopbackCapture capture;
        try
        {
            device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            capture = new LoopbackCapture(device, CAPTURE_BUFFER_MS);
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or NAudio.MmException)
        {
            _log.Warn($"WasapiLoopbackSource - no output device to reattach to yet. Error={exception.Message}");
            return false;
        }

        if (capture.WaveFormat.SampleRate != SampleRate || capture.WaveFormat.Channels != Channels)
        {
            _log.Warn(
                $"WasapiLoopbackSource - format changed, system track stays silent. Was={SampleRate}Hz/{Channels}ch "
                + $"Now={capture.WaveFormat.SampleRate}Hz/{capture.WaveFormat.Channels}ch");
            capture.Dispose();
            return null;
        }

        lock (_gate)
        {
            if (_disposed)
            {
                capture.Dispose();
                return null;
            }

            _device = device;
            _capture = capture;
            _captureOwned = true;
            _endpointVolume = device.AudioEndpointVolume;
            _silentRender = CreateSilentRender(device, capture.WaveFormat, _log);
        }

        try
        {
            RefreshCompensation(_log);
            StartCapture();
            _captureFailed = false;
            _log.Info($"WasapiLoopbackSource - reattached - Device={device.FriendlyName}");
            return true;
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException or NAudio.MmException)
        {
            _log.Warn($"WasapiLoopbackSource - reattach could not start the capture. Error={exception.Message}");
            return false;
        }
    }

    /// <summary>Unhooks and releases the current capture and silent render; errors from a dead device are expected and logged.</summary>
    private void DetachCapture()
    {
        LoopbackCapture capture;
        WasapiOut? render;
        lock (_gate)
        {
            if (!_captureOwned)
            {
                return;
            }

            capture = _capture;
            render = _silentRender;
            _silentRender = null;
            _captureOwned = false;
        }

        capture.DataAvailable -= OnDataAvailable;
        capture.RecordingStopped -= OnRecordingStopped;
        try
        {
            capture.StopRecording();
            render?.Stop();
        }
        catch (Exception exception) when (exception is InvalidOperationException or COMException or NAudio.MmException)
        {
            _log.Warn($"WasapiLoopbackSource - stop reported an error. Error={exception.Message}");
        }

        render?.Dispose();
        capture.Dispose();
    }

    private void RefreshCompensation(ILogSink? log)
    {
        try
        {
            var attenuationDb = _endpointVolume.MasterVolumeLevel;
            var muted = _endpointVolume.Mute;
            var gainDb = Math.Clamp(-attenuationDb, 0f, MAX_COMPENSATION_DB);
            _compensation = muted ? 1f : MathF.Pow(10f, gainDb / 20f);

            if (log != null)
            {
                log.Info($"WasapiLoopbackSource - endpoint volume {attenuationDb:F1} dB, muted={muted}; compensating +{gainDb:F1} dB");
                if (muted)
                {
                    log.Warn("WasapiLoopbackSource - the output device is muted, so system audio will be silent.");
                }
            }
        }
        catch (COMException exception)
        {
            log?.Warn($"WasapiLoopbackSource - endpoint volume unavailable; recording at listening level. Error={exception.Message}");
            _compensation = 1f;
        }
    }

    private static void ApplyGain(Span<byte> chunk, float gain)
    {
        var samples = MemoryMarshal.Cast<byte, float>(chunk[..(chunk.Length & ~3)]);
        for (var index = 0; index < samples.Length; index++)
        {
            samples[index] = Math.Clamp(samples[index] * gain, -1f, 1f);
        }
    }

    /// <summary>
    /// The default render device in loopback mode, with a chosen buffer length. NAudio's own
    /// loopback class fixes the buffer at 100 ms, which is too coarse for a live pipe.
    /// </summary>
    private sealed class LoopbackCapture(MMDevice device, int bufferMilliseconds)
        : WasapiCapture(device, false, bufferMilliseconds)
    {
        protected override AudioClientStreamFlags GetAudioClientStreamFlags() => AudioClientStreamFlags.Loopback;
    }

    public void Dispose()
    {
        ClockLockedPcmWriter? writer;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            writer = _writer;
        }

        // Order: the writer first (it closes the pipe, so ffmpeg sees EOF at once), then the
        // connect thread, so nothing registers after the unregister below, then no more
        // reattaching, and only then the capture, whose thread only ever enqueues.
        _shutdown.Cancel();
        if (writer != null)
        {
            writer.Dispose();
        }
        else
        {
            // ffmpeg never connected; disposing the pipe releases the connect thread.
            _pipe.Dispose();
        }

        var threadsEnded = _connectThread.Join(JOIN_TIMEOUT_MS);
        if (_notificationsRegistered)
        {
            try
            {
                _enumerator.UnregisterEndpointNotificationCallback(this);
            }
            catch (Exception exception) when (exception is COMException or InvalidCastException)
            {
                _log.Warn($"WasapiLoopbackSource - could not unregister device notifications. Error={exception.Message}");
            }
        }

        threadsEnded &= _recoveryThread?.Join(JOIN_TIMEOUT_MS) ?? true;
        DetachCapture();

        var stats = Stats;
        var summary =
            $"WasapiLoopbackSource - stopped - SilenceMs={stats.SilenceMs} TrimmedMs={stats.TrimmedMs} QueueDroppedMs={stats.QueueDroppedMs} "
            + $"MaxLagMs={stats.MaxLagMs} Reattached={Reattachments} ReattachFailures={Volatile.Read(ref _reattachFailures)} CaptureFailed={CaptureFailed}";
        if ((CaptureFailed && stats.SilenceMs > 0) || stats.QueueDroppedMs > 0)
        {
            _log.Warn(summary);
        }
        else
        {
            _log.Info(summary);
        }

        _enumerator.Dispose();
        if (threadsEnded)
        {
            _reattach.Dispose();
            _shutdown.Dispose();
        }
    }
}
