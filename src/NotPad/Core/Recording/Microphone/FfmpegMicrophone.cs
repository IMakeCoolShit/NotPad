using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

namespace NotPad.Core.Recording.Microphone;

/// <summary>
/// The microphone through ffmpeg, the same input a screen recording takes its voice from: dshow on Windows (the
/// microphone chosen in Settings, else the first one), PulseAudio or ALSA on Linux.
/// </summary>
/// <remarks>
/// One ffmpeg writes the take to a WAV file and, alongside it, a small mono copy to stdout that only feeds the level
/// meter. Stopping asks ffmpeg to finish (a <c>q</c> on stdin), so the WAV is closed properly; it is killed only when it
/// does not finish in time.
/// </remarks>
internal sealed class FfmpegMicrophone(Func<string?> ffmpegPath, FfmpegCapabilities capabilities, Func<string?> chosenDevice, ILogSink log)
    : IMicrophone
{
    /// <summary>The take: CD-quality mono, which is all one voice needs.</summary>
    private const int SAMPLE_RATE = 48_000;

    /// <summary>The meter's copy: enough to see how loud it is, small enough to cost nothing.</summary>
    private const int METER_RATE = 8_000;
    private const int METER_CHUNK_BYTES = METER_RATE / 25 * 2;

    /// <summary>How long a microphone may take to deliver its first sound before it is taken as not working.</summary>
    private const int FIRST_SOUND_TIMEOUT_MS = 5_000;
    private const int STOP_TIMEOUT_MS = 5_000;
    private const double FULL_SCALE = 32_768;

    public async Task<IMicrophoneTake> StartAsync(string wavPath, CancellationToken cancellationToken)
    {
        var ffmpeg = ffmpegPath() ?? throw new MicrophoneUnavailableException(MicrophoneUnavailableException.NOT_OPENED_MESSAGE);
        var input = await InputAsync(ffmpeg, cancellationToken) ?? throw new MicrophoneUnavailableException(MicrophoneUnavailableException.NO_MICROPHONE_MESSAGE);
        Take take = new(Arguments(input, wavPath), ffmpeg, log);
        try
        {
            await take.WaitForFirstSoundAsync(TimeSpan.FromMilliseconds(FIRST_SOUND_TIMEOUT_MS), cancellationToken);
            return take;
        }
        catch
        {
            take.Dispose();
            throw;
        }
    }

    /// <summary>The ffmpeg arguments for one take: the microphone, written to <paramref name="wavPath"/> and metered on stdout.</summary>
    internal static IReadOnlyList<string> Arguments(IReadOnlyList<string> input, string wavPath) =>
    [
        "-hide_banner", "-nostats", "-loglevel", "error", "-y",
        .. input,
        "-map", "0:a", "-ac", "1", "-ar", Text(SAMPLE_RATE), "-c:a", "pcm_s16le", wavPath,
        "-map", "0:a", "-ac", "1", "-ar", Text(METER_RATE), "-f", "s16le", "pipe:1"
    ];

    /// <summary>The loudest of <paramref name="samples"/> (16-bit little-endian), 0 to 1.</summary>
    internal static double PeakOf(ReadOnlySpan<byte> samples)
    {
        var peak = 0;
        for (var index = 0; index + 1 < samples.Length; index += 2)
        {
            peak = Math.Max(peak, Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(samples[index..])));
        }

        return Math.Min(1, peak / FULL_SCALE);
    }

    private async Task<IReadOnlyList<string>?> InputAsync(string ffmpeg, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            var chosen = chosenDevice();
            var name = string.IsNullOrEmpty(chosen) ? await capabilities.GetMicrophoneAsync(ffmpeg, cancellationToken) : chosen;
            return name == null ? null : FfmpegArgumentsBuilder.DshowMicrophone(name);
        }

        var pulse = await capabilities.SupportsPulseAsync(ffmpeg, cancellationToken);
        return pulse ? ["-f", "pulse", "-i", "default"] : ["-f", "alsa", "-i", "default"];
    }

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>One running take: the ffmpeg writing it and the reader keeping the meter's level.</summary>
    private sealed class Take : IMicrophoneTake
    {
        private readonly Process _process;
        private readonly ILogSink _log;
        private readonly Task _meter;
        private readonly TaskCompletionSource _firstSound = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _meterBytes;
        private long _peakBits;
        private int _disposed;

        public Take(IReadOnlyList<string> arguments, string ffmpeg, ILogSink log)
        {
            _log = log;
            ProcessStartInfo start = new(ffmpeg)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            _process = new Process { StartInfo = start };
            try
            {
                _process.Start();
            }
            catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
            {
                _process.Dispose();
                throw new MicrophoneUnavailableException(MicrophoneUnavailableException.NOT_OPENED_MESSAGE, exception);
            }

            _ = _process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            _meter = Task.Run(ReadMeterAsync);
        }

        public double TakeLevel() => BitConverter.Int64BitsToDouble(Interlocked.Exchange(ref _peakBits, 0));

        public async Task WaitForFirstSoundAsync(TimeSpan timeout, CancellationToken cancellationToken)
        {
            var ended = _process.WaitForExitAsync(cancellationToken);
            var first = await Task.WhenAny(_firstSound.Task, ended, Task.Delay(timeout, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (first != _firstSound.Task)
            {
                _log.Warn("The microphone gave no sound" + (_process.HasExited ? $" (ffmpeg ended with {_process.ExitCode})" : " in time") + "; no voice is recorded.");
                throw new MicrophoneUnavailableException(MicrophoneUnavailableException.NOT_OPENED_MESSAGE);
            }
        }

        public async Task<long> StopAsync()
        {
            try
            {
                await _process.StandardInput.WriteAsync('q');
                await _process.StandardInput.FlushAsync();
            }
            catch (IOException exception)
            {
                _log.Warn("ffmpeg had already stopped listening for the end of the voice take: " + exception.Message);
            }

            using CancellationTokenSource timeout = new(STOP_TIMEOUT_MS);
            try
            {
                await _process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                _log.Warn("ffmpeg did not finish the voice take in time; it was stopped, and the take may be cut short.");
                FfmpegProcess.TryKill(_process);
            }

            await Task.WhenAny(_meter, Task.Delay(STOP_TIMEOUT_MS, CancellationToken.None));
            return Interlocked.Read(ref _meterBytes) * 1_000 / (METER_RATE * 2);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            FfmpegProcess.TryKill(_process);
            _process.Dispose();
        }

        private async Task ReadMeterAsync()
        {
            var buffer = new byte[METER_CHUNK_BYTES];
            try
            {
                var output = _process.StandardOutput.BaseStream;
                int read;
                while ((read = await output.ReadAsync(buffer)) > 0)
                {
                    Interlocked.Add(ref _meterBytes, read);
                    var peak = PeakOf(buffer.AsSpan(0, read));
                    double seen;
                    long seenBits;
                    do
                    {
                        seenBits = Interlocked.Read(ref _peakBits);
                        seen = BitConverter.Int64BitsToDouble(seenBits);
                    }
                    while (peak > seen && Interlocked.CompareExchange(ref _peakBits, BitConverter.DoubleToInt64Bits(peak), seenBits) != seenBits);

                    _firstSound.TrySetResult();
                }
            }
            catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The take was thrown away while its meter was read: there is nothing more to measure.
                _log.Info("The voice take's meter stopped: " + exception.Message);
            }
        }
    }
}
