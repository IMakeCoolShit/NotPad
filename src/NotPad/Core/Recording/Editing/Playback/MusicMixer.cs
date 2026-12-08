using System.Globalization;
using System.Runtime.InteropServices;

namespace NotPad.Core.Recording.Editing.Playback;

/// <summary>The edit's music as playback hears it: the music, and where in the result playback starts.</summary>
internal sealed record PlaybackMusic(BackgroundMusic Music, double StartResultMs, long ResultDurationMs);

/// <summary>
/// Mixes the edit's music into the speaker's sound while playing, as a save mixes it: looped from where the playhead is
/// in the result, at its volume and through its fades, and lowered while the recording's own sound is heard.
/// </summary>
/// <remarks>
/// One ffmpeg decodes the music, looping, at the playback speed, in the speaker's format; each chunk of the
/// recording's sound fed to the speaker has the same length of music added to it. Ducking follows the loudest sample
/// of each chunk, gliding towards <see cref="BackgroundMusic.DUCKED_LEVEL"/> and back as a save's compressor does.
/// A music decoder that cannot start or breaks off leaves the recording's own sound playing on its own.
/// </remarks>
internal sealed class MusicMixer : IDisposable
{
    private const int BYTES_PER_SAMPLE = sizeof(float);
    private const double MILLISECONDS_PER_SECOND = 1_000;

    private readonly PlaybackMusic _music;
    private readonly int _sampleRate;
    private readonly int _channels;
    private readonly double _speed;
    private readonly ILogSink _log;
    private FfmpegPipe? _pipe;
    private byte[] _scratch = [];
    private long _mixedBytes;
    private double _duck = 1;

    public MusicMixer(string ffmpegPath, PlaybackMusic music, int sampleRate, int channels, double speed, ILogSink log)
    {
        _music = music;
        _sampleRate = sampleRate;
        _channels = channels;
        _speed = speed;
        _log = log;
        try
        {
            _pipe = FfmpegPipe.Start(ffmpegPath, Arguments(music, sampleRate, channels, speed));
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            _log.Warn($"MusicMixer - Music decoder could not start; playing without it. Reason={exception.Message}");
        }
    }

    /// <summary>The music decoder's arguments: looped forever from where the result starts, at <paramref name="speed"/>.</summary>
    internal static IReadOnlyList<string> Arguments(PlaybackMusic music, int sampleRate, int channels, double speed)
    {
        List<string> arguments =
        [
            "-stream_loop", "-1",
            "-ss", FfmpegProcess.Seconds((long)Math.Round(music.Music.MusicMsAt(music.StartResultMs))),
            "-i", music.Music.Path,
            "-map", "0:a:0",
            "-vn", "-sn", "-dn"
        ];
        if (speed != 1)
        {
            arguments.AddRange(["-af", Mp4Cutter.AtempoChain(speed)]);
        }

        arguments.AddRange(
        [
            "-ac", channels.ToString(CultureInfo.InvariantCulture),
            "-ar", sampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "f32le",
            "pipe:1"
        ]);
        return FfmpegProcess.Quiet([.. arguments]);
    }

    /// <summary>
    /// Adds the next <paramref name="count"/> bytes of music to <paramref name="pcm"/> (float samples, the speaker's
    /// format), each sample at the music's gain at its moment of the result, ducked under what is already there.
    /// </summary>
    public async Task MixAsync(byte[] pcm, int count, CancellationToken token)
    {
        var frameBytes = _channels * BYTES_PER_SAMPLE;
        count -= count % frameBytes;
        if (count <= 0)
        {
            return;
        }

        if (_scratch.Length < count)
        {
            _scratch = new byte[count];
        }

        var read = await ReadMusicAsync(count, token);
        Mix(pcm.AsSpan(0, count), _scratch.AsSpan(0, read));
        _mixedBytes += count;
    }

    /// <summary>Stops the music decoder; safe from the stop token's callback while a read is under way.</summary>
    public void Dispose() => Interlocked.Exchange(ref _pipe, null)?.Dispose();

    /// <summary>The music's gain for one sample frame at <paramref name="resultMs"/>: silent past the result's end.</summary>
    internal static double GainAt(PlaybackMusic music, double resultMs) =>
        resultMs >= music.ResultDurationMs ? 0 : music.Music.GainAt(resultMs, music.ResultDurationMs);

    /// <summary>
    /// The ducking level after one chunk whose loudest sample is <paramref name="loudest"/>: towards the ducked level
    /// while it is above the threshold, back towards 1 otherwise, no faster than the attack and release allow.
    /// </summary>
    internal static double NextDuck(double duck, float loudest, double chunkMs, bool lowerUnderSpeech)
    {
        if (!lowerUnderSpeech)
        {
            return 1;
        }

        var target = loudest > BackgroundMusic.DUCK_THRESHOLD ? BackgroundMusic.DUCKED_LEVEL : 1;
        var rate = target < duck ? BackgroundMusic.DUCK_ATTACK_MS : BackgroundMusic.DUCK_RELEASE_MS;
        var step = (1 - BackgroundMusic.DUCKED_LEVEL) * Math.Min(1, chunkMs / rate);
        return target < duck ? Math.Max(target, duck - step) : Math.Min(target, duck + step);
    }

    private async Task<int> ReadMusicAsync(int count, CancellationToken token)
    {
        var read = 0;
        if (_pipe is not { } pipe)
        {
            return 0;
        }

        try
        {
            while (read < count)
            {
                var got = await pipe.Output.ReadAsync(_scratch.AsMemory(read, count - read), token);
                if (got == 0)
                {
                    break;
                }

                read += got;
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            token.ThrowIfCancellationRequested();
            _log.Warn($"MusicMixer - Music stream broke off; playing without it. Reason={exception.Message}");
            Dispose();
        }

        return read - (read % (_channels * BYTES_PER_SAMPLE));
    }

    private void Mix(Span<byte> pcm, ReadOnlySpan<byte> music)
    {
        var samples = MemoryMarshal.Cast<byte, float>(pcm);
        var musicSamples = MemoryMarshal.Cast<byte, float>(music);
        var loudest = 0f;
        foreach (var sample in samples)
        {
            loudest = Math.Max(loudest, Math.Abs(sample));
        }

        var frames = samples.Length / _channels;
        var chunkMs = frames * MILLISECONDS_PER_SECOND / _sampleRate * _speed;
        var startDuck = _duck;
        _duck = NextDuck(_duck, loudest, chunkMs, _music.Music.LowerUnderSpeech);
        var firstResultMs = _music.StartResultMs + (_mixedBytes / (double)(_channels * BYTES_PER_SAMPLE) / _sampleRate * MILLISECONDS_PER_SECOND * _speed);
        var musicFrames = musicSamples.Length / _channels;
        for (var frame = 0; frame < Math.Min(frames, musicFrames); frame++)
        {
            var along = frames <= 1 ? 1 : (double)frame / (frames - 1);
            var resultMs = firstResultMs + (frame * MILLISECONDS_PER_SECOND / _sampleRate * _speed);
            var gain = (float)(GainAt(_music, resultMs) * (startDuck + ((_duck - startDuck) * along)));
            for (var channel = 0; channel < _channels; channel++)
            {
                var index = (frame * _channels) + channel;
                samples[index] += musicSamples[index] * gain;
            }
        }
    }
}
