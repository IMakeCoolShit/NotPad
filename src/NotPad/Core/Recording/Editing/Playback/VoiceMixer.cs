using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace NotPad.Core.Recording.Editing.Playback;

/// <summary>The edit's voice-overs as playback hears them, from where playback starts in the result.</summary>
internal sealed record PlaybackVoices(IReadOnlyList<VoiceOver> Voices, double StartResultMs);

/// <summary>
/// Mixes the edit's voice-overs into the speaker's sound while playing, as a save mixes them: each from its moment of
/// the result, at its volume, before the music, so the music is lowered under them too.
/// </summary>
/// <remarks>
/// One ffmpeg decodes every voice-over into one stream starting where the playhead is in the result, at the playback
/// speed, in the speaker's format, padded with silence for as long as playing goes on. A decoder that cannot start or
/// breaks off leaves the rest of the sound playing without the voices.
/// </remarks>
internal sealed class VoiceMixer : IDisposable
{
    private const int BYTES_PER_SAMPLE = sizeof(float);

    private readonly int _channels;
    private readonly ILogSink _log;
    private FfmpegPipe? _pipe;
    private byte[] _scratch = [];

    public VoiceMixer(string ffmpegPath, PlaybackVoices voices, int sampleRate, int channels, double speed, ILogSink log)
    {
        _channels = channels;
        _log = log;
        try
        {
            _pipe = FfmpegPipe.Start(ffmpegPath, Arguments(voices, sampleRate, channels, speed));
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            _log.Warn($"VoiceMixer - Voice decoder could not start; playing without it. Reason={exception.Message}");
        }
    }

    /// <summary>The voice decoder's arguments: every voice at its moment, from <see cref="PlaybackVoices.StartResultMs"/> on.</summary>
    internal static IReadOnlyList<string> Arguments(PlaybackVoices voices, int sampleRate, int channels, double speed)
    {
        List<string> arguments = [];
        StringBuilder graph = new();
        for (var index = 0; index < voices.Voices.Count; index++)
        {
            var voice = voices.Voices[index];
            arguments.AddRange(["-i", voice.Path]);
            graph.Append(CultureInfo.InvariantCulture, $"[{index}:a]{Mp4Cutter.VoiceTrim(voice)}aformat=sample_fmts=fltp:channel_layouts=stereo,volume=volume={voice.ClampedVolume:0.####},")
                .Append(CultureInfo.InvariantCulture, $"adelay=delays={voice.AtResultMs}:all=1,apad[v{index}];");
        }

        for (var index = 0; index < voices.Voices.Count; index++)
        {
            graph.Append(CultureInfo.InvariantCulture, $"[v{index}]");
        }

        if (voices.Voices.Count > 1)
        {
            graph.Append(CultureInfo.InvariantCulture, $"amix=inputs={voices.Voices.Count}:duration=first:dropout_transition=0:normalize=0,");
        }

        graph.Append(CultureInfo.InvariantCulture, $"atrim=start={FfmpegProcess.Seconds((long)Math.Round(voices.StartResultMs))},asetpts=PTS-STARTPTS");
        if (speed != 1)
        {
            graph.Append(',').Append(Mp4Cutter.AtempoChain(speed));
        }

        graph.Append("[o]");
        arguments.AddRange(
        [
            "-filter_complex", graph.ToString(),
            "-map", "[o]",
            "-ac", channels.ToString(CultureInfo.InvariantCulture),
            "-ar", sampleRate.ToString(CultureInfo.InvariantCulture),
            "-f", "f32le",
            "pipe:1"
        ]);
        return FfmpegProcess.Quiet([.. arguments]);
    }

    /// <summary>Adds the next <paramref name="count"/> bytes of the voices to <paramref name="pcm"/> (float samples, the speaker's format).</summary>
    public async Task MixAsync(byte[] pcm, int count, CancellationToken token)
    {
        count -= count % (_channels * BYTES_PER_SAMPLE);
        if (count <= 0 || _pipe is not { } pipe)
        {
            return;
        }

        if (_scratch.Length < count)
        {
            _scratch = new byte[count];
        }

        var read = 0;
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
            _log.Warn($"VoiceMixer - Voice stream broke off; playing without it. Reason={exception.Message}");
            Dispose();
        }

        read -= read % (_channels * BYTES_PER_SAMPLE);
        var samples = MemoryMarshal.Cast<byte, float>(pcm.AsSpan(0, count));
        var voice = MemoryMarshal.Cast<byte, float>(_scratch.AsSpan(0, read));
        for (var index = 0; index < Math.Min(samples.Length, voice.Length); index++)
        {
            samples[index] += voice[index];
        }
    }

    /// <summary>Stops the voice decoder; safe from the stop token's callback while a read is under way.</summary>
    public void Dispose() => Interlocked.Exchange(ref _pipe, null)?.Dispose();
}
