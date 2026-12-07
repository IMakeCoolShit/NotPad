using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NotPad.Core.Recording.Editing.Playback;

namespace NotPad.Core.Recording.Windows;

/// <summary>
/// The editor's speaker on Windows: the default output device through WASAPI in shared mode, fed float PCM in the
/// device's own mix format so Windows does no resampling of its own.
/// </summary>
/// <remarks>
/// The clock is the lesser of what the device says it has played and what it has taken from the buffer: the device's
/// count runs on through silence when the buffer is empty, and the buffer's count runs ahead of the speaker by the
/// device latency; the smaller one is never ahead of what was heard.
/// A device that stops on its own (unplugged, reset by Windows) or throws when asked where it is marks itself
/// <see cref="IsFaulted"/>; playback then runs on without it.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WasapiPcmOutput : IPcmOutput
{
    private const int LATENCY_MS = 80;
    private const int BUFFER_SECONDS = 5;
    private const double MILLISECONDS_PER_SECOND = 1_000;

    private readonly Lock _gate = new();
    private readonly MMDeviceEnumerator _enumerator;
    private readonly MMDevice _device;
    private readonly WasapiOut _output;
    private readonly BufferedWaveProvider _buffer;
    private readonly VolumeSampleProvider _volume;
    private readonly double _bytesPerMs;
    private readonly ILogSink _log;
    private long _written;
    private double _lastPlayedMs;
    private bool _playing;
    private bool _disposed;
    private volatile bool _faulted;

    private WasapiPcmOutput(MMDeviceEnumerator enumerator, MMDevice device, int sampleRate, int channels, ILogSink log)
    {
        _enumerator = enumerator;
        _device = device;
        _log = log;
        SampleRate = sampleRate;
        Channels = channels;

        var format = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
        _bytesPerMs = format.AverageBytesPerSecond / MILLISECONDS_PER_SECOND;
        _buffer = new BufferedWaveProvider(format)
        {
            BufferDuration = TimeSpan.FromSeconds(BUFFER_SECONDS),
            DiscardOnBufferOverflow = true,
            ReadFully = true
        };
        _volume = new VolumeSampleProvider(_buffer.ToSampleProvider());
        _output = new WasapiOut(device, AudioClientShareMode.Shared, true, LATENCY_MS);
        _output.Init(new SampleToWaveProvider(_volume));
        _output.PlaybackStopped += OnPlaybackStopped;
    }

    public int SampleRate { get; }

    public int Channels { get; }

    public double BufferedMs
    {
        get
        {
            lock (_gate)
            {
                return _disposed ? 0 : _buffer.BufferedBytes / _bytesPerMs;
            }
        }
    }

    public double PlayedMs
    {
        get
        {
            lock (_gate)
            {
                if (_disposed || !_playing || _faulted)
                {
                    return _disposed ? 0 : _lastPlayedMs;
                }

                try
                {
                    var taken = _written - _buffer.BufferedBytes;
                    _lastPlayedMs = Math.Max(0, Math.Min(taken, _output.GetPosition())) / _bytesPerMs;
                }
                catch (COMException exception)
                {
                    MarkFaulted(exception.Message);
                }

                return _lastPlayedMs;
            }
        }
    }

    public bool IsFaulted => _faulted;

    public float Volume
    {
        get => _volume.Volume;
        set => _volume.Volume = Math.Clamp(value, 0f, 1f);
    }

    /// <summary>The default output device, or null when there is none or it cannot be opened (logged).</summary>
    public static WasapiPcmOutput? TryOpen(ILogSink log)
    {
        MMDeviceEnumerator? enumerator = null;
        MMDevice? device = null;
        try
        {
            enumerator = new MMDeviceEnumerator();
            device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var mix = device.AudioClient.MixFormat;
            var output = new WasapiPcmOutput(enumerator, device, mix.SampleRate, mix.Channels, log);
            log.Info($"WasapiPcmOutput - Opened. SampleRate={mix.SampleRate} Channels={mix.Channels} Device={device.FriendlyName}");
            return output;
        }
        catch (Exception exception) when (exception is COMException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            log.Warn($"WasapiPcmOutput - No speaker; playing without sound. Reason={exception.Message}");
            device?.Dispose();
            enumerator?.Dispose();
            return null;
        }
    }

    public void Write(byte[] pcm, int offset, int count)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _buffer.AddSamples(pcm, offset, count);
            _written += count;
        }
    }

    public void Play()
    {
        lock (_gate)
        {
            if (_disposed || _playing)
            {
                return;
            }

            try
            {
                _output.Play();
                _playing = true;
            }
            catch (COMException exception)
            {
                MarkFaulted(exception.Message);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        _output.PlaybackStopped -= OnPlaybackStopped;
        try
        {
            _output.Stop();
            _output.Dispose();
        }
        catch (COMException exception)
        {
            // A device already gone can refuse to be stopped; there is nothing more to release on it.
            _log.Warn($"WasapiPcmOutput - Speaker could not be closed cleanly. Reason={exception.Message}");
        }

        _device.Dispose();
        _enumerator.Dispose();
    }

    /// <summary>Raised on NAudio's playback thread: a stop nobody asked for means the device has gone.</summary>
    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            MarkFaulted(e.Exception?.Message ?? "stopped by the device");
        }
    }

    private void MarkFaulted(string reason)
    {
        if (_faulted)
        {
            return;
        }

        _faulted = true;
        _log.Warn($"WasapiPcmOutput - Speaker failed; playback carries on without sound. Reason={reason}");
    }
}
