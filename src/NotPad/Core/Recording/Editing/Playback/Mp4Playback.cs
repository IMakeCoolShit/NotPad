using System.Buffers;
using System.Globalization;
using System.Threading.Channels;

namespace NotPad.Core.Recording.Editing.Playback;

/// <summary>
/// What to play: the file, the kept spans from the playhead on, the frame size, whether to decode sound, how fast
/// (<see cref="Mp4Playback.MIN_SPEED"/> to <see cref="Mp4Playback.MAX_SPEED"/>; 1 is as recorded), and where the sound
/// is muted, in source time.
/// </summary>
internal sealed record Mp4PlaybackRequest(
    string FfmpegPath, string SourcePath, IReadOnlyList<TimeRange> Segments, PreviewSize Size, bool WithAudio, double Speed = 1)
{
    /// <summary>Where the edit mutes the sound, in source time: played as silence, as the saved result will be.</summary>
    public IReadOnlyList<TimeRange> Muted { get; init; } = [];

    /// <summary>Where the edit plays faster, in source time: played faster again on top of <see cref="Speed"/>, as saved.</summary>
    public IReadOnlyList<SpeedRange> SpedUp { get; init; } = [];

    /// <summary>The sound clean-up the edit asks for: heard while playing, through the same filters a save uses.</summary>
    public SoundCleanup Sound { get; init; } = SoundCleanup.None;

    /// <summary>How loud each source moment plays (volumes and part fades), or null when nothing changes it.</summary>
    public Func<double, double>? Gain { get; init; }

    /// <summary>The edit's music, mixed in from where playback starts in the result; null for none.</summary>
    public PlaybackMusic? Music { get; init; }

    /// <summary>The edit's voice-overs, mixed in before the music from where playback starts in the result; null for none.</summary>
    public PlaybackVoices? Voices { get; init; }

    /// <summary>False when the recording has no sound of its own, so only the music (if any) is decoded.</summary>
    public bool SourceHasSound { get; init; } = true;

    /// <summary>
    /// How long to play on after the spans, in the result: silence, with the music and voice-overs mixed over it, as a
    /// save goes on past the video's end under a caption. No pictures come in it.
    /// </summary>
    public long TailMs { get; init; }

    /// <summary>The speed asked for, within what the decoders can do.</summary>
    public double ClampedSpeed => Math.Clamp(Speed, Mp4Playback.MIN_SPEED, Mp4Playback.MAX_SPEED);
}

/// <summary>One decoded picture: when it is due in played time, the source moment it shows, and its BGRA pixels.</summary>
/// <remarks><see cref="Pixels"/> is pooled and may be longer than one frame; hand it back with <see cref="Mp4Playback.ReturnFrame"/>.</remarks>
internal readonly record struct PlaybackFrame(double PlayedMs, double SourceMs, byte[] Pixels);

/// <summary>
/// Plays an MP4's kept parts with sound: one ffmpeg per kept span streams raw BGRA frames at preview size, another
/// streams float PCM to the speaker, and the speaker's progress is the clock the pictures follow.
/// </summary>
/// <remarks>
/// <para>
/// Both decoders run ahead of the clock on background tasks: pictures into a short queue, sound up to a second into the
/// speaker's buffer. Each span's sound is cut or padded to exactly its length, so after a cut the sound and the
/// played-time clock stay in step and the next span's pictures line up with it.
/// </para>
/// <para>
/// With no speaker (not Windows, no device) or no sound in the file, a wall clock started at the first picture
/// stands in. Disposing stops everything at once and kills both ffmpeg processes.
/// </para>
/// <para>
/// At another speed the decoders do the work: pictures are retimed with <c>setpts</c> and the sound with
/// <c>atempo</c>, which keeps its pitch. Played time is then shorter or longer than the source it covers, by exactly
/// the speed, so <see cref="SourcePositionMs"/> is the played time times the speed. A part the edit speeds up plays
/// faster again, as it is saved; past <see cref="SpeedRange.MAX_SOUND_FACTOR"/> times, silent.
/// </para>
/// <para>
/// A speaker lost mid-play (unplugged, reset, or simply no longer playing what it has been given for
/// <see cref="STALL_MS"/>) must not freeze the picture: the clock carries on from what was last heard on the wall
/// clock, the sound decoder stops, and one warning is logged. Nothing is shown to the user.
/// </para>
/// </remarks>
internal sealed class Mp4Playback : IDisposable
{
    internal const int FRAMES_PER_SECOND = 30;
    internal const double FRAME_MS = 1_000d / FRAMES_PER_SECOND;

    /// <summary>The slowest playback: half speed, the lowest a single <c>atempo</c> takes.</summary>
    internal const double MIN_SPEED = 0.5;

    /// <summary>The fastest playback: double speed, the highest a single <c>atempo</c> takes.</summary>
    internal const double MAX_SPEED = 2;

    private const int QUEUED_FRAMES = 6;
    private const double AUDIO_AHEAD_MS = 1_000;
    private const double PREBUFFER_MS = 250;
    private const int WAIT_MS = 10;
    private const int AUDIO_CHUNK_BYTES = 16_384;
    private const int BYTES_PER_SAMPLE = sizeof(float);
    private const double MILLISECONDS_PER_SECOND = 1_000;
    private const long NOT_STARTED = long.MinValue;

    /// <summary>How long a speaker may hold sound without playing any of it before it is given up on.</summary>
    internal const double STALL_MS = 750;

    private readonly Mp4PlaybackRequest _request;
    private readonly IPcmOutput? _audio;
    private readonly TimeProvider _time;
    private readonly ILogSink _log;
    private readonly Channel<PlaybackFrame> _frames;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _speakerGate = new();
    private long _wallStartedAt = NOT_STARTED;
    private volatile bool _audioPlaying;
    private long _speakerLostAt = NOT_STARTED;
    private double _speakerLostAtMs;
    private double _lastHeardMs = -1;
    private long _lastHeardAt;
    private int _disposed;
    private MusicMixer? _mixer;
    private VoiceMixer? _voiceMixer;
    private byte[]? _mixBuffer;

    /// <param name="audio">The speaker, owned from here on; null plays silently on a wall clock.</param>
    public Mp4Playback(Mp4PlaybackRequest request, IPcmOutput? audio, TimeProvider time, ILogSink log)
    {
        _request = request;
        _audio = request.WithAudio ? audio : null;
        if (!request.WithAudio)
        {
            audio?.Dispose();
        }

        _time = time;
        _log = log;
        Speed = request.ClampedSpeed;
        TotalMs = PlaybackSegments.PlayedMs(request.Segments, request.SpedUp, Speed) + (request.TailMs / Speed);
        _frames = Channel.CreateBounded<PlaybackFrame>(new BoundedChannelOptions(QUEUED_FRAMES)
        {
            SingleReader = true,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.Wait
        });
    }

    public IReadOnlyList<TimeRange> Segments => _request.Segments;

    public PreviewSize Size => _request.Size;

    /// <summary>How fast this plays: 1 is as recorded.</summary>
    public double Speed { get; }

    /// <summary>How long everything this plays takes to play, at <see cref="Speed"/>.</summary>
    public double TotalMs { get; }

    /// <summary>True when the sound is heard and drives the clock; false once the speaker has been lost.</summary>
    public bool HasSound => _audio != null && !SpeakerLost();

    /// <summary>How far into <see cref="Segments"/> playback has got, in milliseconds.</summary>
    public double PlayedMs
    {
        get
        {
            if (_audio != null)
            {
                return SpeakerPlayedMs(_audio);
            }

            var startedAt = Interlocked.Read(ref _wallStartedAt);
            return startedAt == NOT_STARTED ? 0 : _time.GetElapsedTime(startedAt).TotalMilliseconds;
        }
    }

    /// <summary>The source moment on screen now, or null once everything has played.</summary>
    public double? SourcePositionMs => PlaybackSegments.SourceAt(_request.Segments, _request.SpedUp, Speed, PlayedMs);

    public bool IsEnded => PlayedMs >= TotalMs;

    public float Volume
    {
        set
        {
            if (_audio != null)
            {
                _audio.Volume = value;
            }
        }
    }

    /// <summary>The video decoder's ffmpeg arguments for one span, played at <paramref name="speed"/>.</summary>
    internal static IReadOnlyList<string> VideoArguments(string sourcePath, TimeRange segment, PreviewSize size, double speed = 1)
    {
        var retime = speed == 1 ? string.Empty : string.Create(CultureInfo.InvariantCulture, $"setpts=(PTS-STARTPTS)/{speed},");
        return FfmpegProcess.Quiet(
            "-ss", FfmpegProcess.Seconds(segment.StartMs),
            "-i", sourcePath,
            "-t", FfmpegProcess.Seconds(PlayedLengthMs(segment.LengthMs, speed)),
            "-an", "-sn", "-dn",
            "-vf", string.Create(CultureInfo.InvariantCulture, $"{retime}fps={FRAMES_PER_SECOND},{size.ScaleFilter()},format=bgra"),
            "-f", "rawvideo",
            "pipe:1");
    }

    /// <summary>
    /// The sound decoder's ffmpeg arguments for one span, in the speaker's format, played at <paramref name="speed"/> and
    /// cleaned up as <paramref name="sound"/> says (after the speed, as a save does).
    /// </summary>
    internal static IReadOnlyList<string> AudioArguments(
        string sourcePath, TimeRange segment, int sampleRate, int channels, double speed = 1, SoundCleanup? sound = null)
    {
        List<string> arguments =
        [
            "-ss", FfmpegProcess.Seconds(segment.StartMs),
            "-i", sourcePath,
            "-t", FfmpegProcess.Seconds(PlayedLengthMs(segment.LengthMs, speed)),
            "-map", "0:a:0",
            "-vn", "-sn", "-dn"
        ];
        List<string> filters = [];
        if (speed != 1)
        {
            // atempo keeps the pitch, so faster speech is still readable rather than chipmunked.
            filters.Add(Mp4Cutter.AtempoChain(speed));
        }

        filters.AddRange(Mp4Cutter.CleanupFilters(sound ?? SoundCleanup.None));
        if (filters.Count > 0)
        {
            arguments.AddRange(["-af", string.Join(',', filters)]);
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

    /// <summary>The exact number of PCM bytes <paramref name="lengthMs"/> of played sound holds, whole sample frames only.</summary>
    internal static long AudioBytesFor(double lengthMs, int sampleRate, int channels) =>
        (long)Math.Round(lengthMs * sampleRate / MILLISECONDS_PER_SECOND) * channels * BYTES_PER_SAMPLE;

    /// <summary>
    /// Silences the PCM in <paramref name="pcm"/> that falls in a muted range: the bytes are the span
    /// <paramref name="segment"/>'s sound from byte <paramref name="bytesBefore"/> on, played at <paramref name="speed"/>.
    /// Whole sample frames only, so the channels stay in step.
    /// </summary>
    internal static void SilenceMuted(
        Span<byte> pcm, long bytesBefore, TimeRange segment, IReadOnlyList<TimeRange> muted, int sampleRate, int channels, double speed)
    {
        foreach (var range in muted)
        {
            var from = Math.Max(range.StartMs, segment.StartMs);
            var to = Math.Min(range.EndMs, segment.EndMs);
            if (to <= from)
            {
                continue;
            }

            var fromByte = AudioBytesFor((from - segment.StartMs) / speed, sampleRate, channels);
            var toByte = to >= segment.EndMs ? long.MaxValue : AudioBytesFor((to - segment.StartMs) / speed, sampleRate, channels);
            var start = Math.Max(fromByte, bytesBefore);
            var end = Math.Min(toByte, bytesBefore + pcm.Length);
            if (end > start)
            {
                pcm.Slice((int)(start - bytesBefore), (int)(end - start)).Clear();
            }
        }
    }

    /// <summary>How long <paramref name="sourceLengthMs"/> of the recording takes to play at <paramref name="speed"/>, to the millisecond.</summary>
    internal static long PlayedLengthMs(long sourceLengthMs, double speed) => (long)Math.Round(sourceLengthMs / speed);

    /// <summary>Starts both decoders.</summary>
    public void Start()
    {
        var token = _stop.Token;
        _ = Task.Run(() => RunVideoAsync(token), CancellationToken.None);
        if (_audio is { } audio)
        {
            _ = Task.Run(() => RunAudioAsync(audio, token), CancellationToken.None);
        }
    }

    /// <summary>
    /// The latest decoded picture that is due by now, if a new one is; pictures it skips over are recycled. The caller
    /// hands the one returned back with <see cref="ReturnFrame"/> once it has copied it.
    /// </summary>
    public bool TryTakeFrame(out PlaybackFrame frame)
    {
        frame = default;
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        var due = PlayedMs + (FRAME_MS / 2);
        PlaybackFrame? chosen = null;
        while (_frames.Reader.TryPeek(out var next) && next.PlayedMs <= due && _frames.Reader.TryRead(out next))
        {
            if (chosen is { } skipped)
            {
                ReturnFrame(skipped);
            }

            chosen = next;
        }

        frame = chosen ?? default;
        return chosen != null;
    }

    public void ReturnFrame(PlaybackFrame frame) => ArrayPool<byte>.Shared.Return(frame.Pixels);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _audio?.Dispose();
        while (_frames.Reader.TryRead(out var frame))
        {
            ReturnFrame(frame);
        }

        // The token source is not disposed: a decoder task may still be registering on its token as it winds down.
    }

    private async Task RunVideoAsync(CancellationToken token)
    {
        var frameBytes = _request.Size.FrameBytes;
        double playedBase = 0;
        try
        {
            foreach (var segment in _request.Segments)
            {
                var frames = 0;
                var rate = RateOf(segment);
                var playedLength = segment.LengthMs / rate;
                using (var pipe = FfmpegPipe.Start(_request.FfmpegPath, VideoArguments(_request.SourcePath, segment, _request.Size, rate)))
                using (token.Register(pipe.Dispose))
                {
                    for (var offset = 0d; offset < playedLength; offset = ++frames * FRAME_MS)
                    {
                        var pixels = ArrayPool<byte>.Shared.Rent(frameBytes);
                        if (!await TryReadFrameAsync(pipe.Output, pixels, frameBytes, token))
                        {
                            ArrayPool<byte>.Shared.Return(pixels);
                            break;
                        }

                        MarkWallClockStarted();
                        PlaybackFrame frame = new(playedBase + offset, segment.StartMs + (offset * rate), pixels);
                        if (!_frames.Writer.TryWrite(frame))
                        {
                            try
                            {
                                await _frames.Writer.WriteAsync(frame, token);
                            }
                            catch (OperationCanceledException)
                            {
                                ArrayPool<byte>.Shared.Return(pixels);
                                throw;
                            }
                        }
                    }

                    if (frames == 0 && !token.IsCancellationRequested)
                    {
                        _log.Warn($"Mp4Playback - No pictures decoded. StartMs={segment.StartMs} Stderr={pipe.StderrTail.Trim()}");
                    }
                }

                playedBase += playedLength;
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped: paused, sought, or the editor closed.
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            _log.Warn($"Mp4Playback - Video decoder could not start. Reason={exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested)
            {
                _log.Warn($"Mp4Playback - Video stream broke off. Reason={exception.Message}");
            }
        }
        finally
        {
            // With no pictures at all the wall clock must still run, or playback would never reach its end.
            MarkWallClockStarted();
        }
    }

    private static async Task<bool> TryReadFrameAsync(Stream output, byte[] pixels, int frameBytes, CancellationToken token)
    {
        try
        {
            await output.ReadExactlyAsync(pixels.AsMemory(0, frameBytes), token);
            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }

    private async Task RunAudioAsync(IPcmOutput audio, CancellationToken token)
    {
        var buffer = new byte[AUDIO_CHUNK_BYTES];
        var silence = new byte[AUDIO_CHUNK_BYTES];
        _mixer = _request.Music is { } music
            ? new MusicMixer(_request.FfmpegPath, music, audio.SampleRate, audio.Channels, Speed, _log)
            : null;
        _voiceMixer = _request.Voices is { Voices.Count: > 0 } voices
            ? new VoiceMixer(_request.FfmpegPath, voices, audio.SampleRate, audio.Channels, Speed, _log)
            : null;
        var mixer = _mixer;
        var voiceMixer = _voiceMixer;
        using var stopping = token.Register(() =>
        {
            mixer?.Dispose();
            voiceMixer?.Dispose();
        });
        try
        {
            foreach (var segment in _request.Segments)
            {
                var expected = AudioBytesFor(segment.LengthMs / RateOf(segment), audio.SampleRate, audio.Channels);

                // Sped up past what can be followed, the part plays silent, as it is saved.
                var written = _request.SourceHasSound && SpeedRange.KeepsSound(PlaybackSegments.FactorOf(segment, _request.SpedUp))
                    ? await StreamSegmentAsync(audio, segment, buffer, expected, token)
                    : 0;

                // Short (the sound ended early, or there is none): silence keeps the clock running the span's length.
                while (written < expected)
                {
                    if (!await WaitForRoomAsync(audio, token))
                    {
                        return;
                    }

                    var count = (int)Math.Min(silence.Length, expected - written);
                    await FeedAsync(audio, silence, count, token);
                    written += count;
                }
            }

            // On past the video's end: silence, the music and voice-overs mixed over it.
            var tail = AudioBytesFor(_request.TailMs / Speed, audio.SampleRate, audio.Channels);
            for (long fed = 0; fed < tail;)
            {
                if (!await WaitForRoomAsync(audio, token))
                {
                    return;
                }

                var count = (int)Math.Min(silence.Length, tail - fed);
                await FeedAsync(audio, silence, count, token);
                fed += count;
            }

            // A clip shorter than the pre-buffer: start it now it is all there.
            StartAudio(audio);
        }
        catch (OperationCanceledException)
        {
            // Stopped.
        }
        finally
        {
            _mixer?.Dispose();
            _voiceMixer?.Dispose();
        }
    }

    /// <summary>Decodes one span's sound into the speaker, at most <paramref name="expected"/> bytes; returns how many went in.</summary>
    private async Task<long> StreamSegmentAsync(IPcmOutput audio, TimeRange segment, byte[] buffer, long expected, CancellationToken token)
    {
        long written = 0;
        var rate = RateOf(segment);
        try
        {
            using var pipe = FfmpegPipe.Start(
                _request.FfmpegPath, AudioArguments(_request.SourcePath, segment, audio.SampleRate, audio.Channels, rate, _request.Sound));
            using var stopping = token.Register(pipe.Dispose);
            while (written < expected)
            {
                if (!await WaitForRoomAsync(audio, token))
                {
                    return written;
                }

                var read = await pipe.Output.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, expected - written)), token);
                if (read == 0)
                {
                    break;
                }

                if (_request.Muted.Count > 0)
                {
                    SilenceMuted(buffer.AsSpan(0, read), written, segment, _request.Muted, audio.SampleRate, audio.Channels, rate);
                }

                if (_request.Gain is { } gainAt)
                {
                    var firstSourceMs = segment.StartMs + (written / (double)(sizeof(float) * audio.Channels) / audio.SampleRate * 1_000 * rate);
                    SoundShaping.Apply(buffer.AsSpan(0, read), audio.Channels, audio.SampleRate, firstSourceMs, rate, gainAt);
                }

                await FeedAsync(audio, buffer, read, token);
                written += read;
            }

            if (written == 0 && !token.IsCancellationRequested)
            {
                _log.Warn($"Mp4Playback - No sound decoded; playing silence. StartMs={segment.StartMs} Stderr={pipe.StderrTail.Trim()}");
            }
        }
        catch (Exception exception) when (ExceptionFilters.IsProcessStartFailure(exception))
        {
            _log.Warn($"Mp4Playback - Sound decoder could not start; playing silence. Reason={exception.Message}");
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            token.ThrowIfCancellationRequested();
            _log.Warn($"Mp4Playback - Sound stream broke off; playing silence. Reason={exception.Message}");
        }

        // A sample split by a short read must not shift every later sample by a byte or two.
        var misaligned = written % (audio.Channels * BYTES_PER_SAMPLE);
        if (misaligned != 0)
        {
            var pad = (int)Math.Min(audio.Channels * BYTES_PER_SAMPLE - misaligned, expected - written);
            Array.Clear(buffer, 0, pad);
            await FeedAsync(audio, buffer, pad, token);
            written += pad;
        }

        return written;
    }

    /// <summary>Waits until the speaker has room for more; false when it has been lost and nothing more should go in.</summary>
    private async Task<bool> WaitForRoomAsync(IPcmOutput audio, CancellationToken token)
    {
        while (!SpeakerLost() && audio.BufferedMs > AUDIO_AHEAD_MS)
        {
            await Task.Delay(WAIT_MS, token);
        }

        return !SpeakerLost();
    }

    /// <summary>Hands sound to the speaker, with the music mixed in first when there is any.</summary>
    private async Task FeedAsync(IPcmOutput audio, byte[] pcm, int count, CancellationToken token)
    {
        if (_mixer != null || _voiceMixer != null)
        {
            // Mixed in a copy: the caller's buffer may be the shared silence. Voices first, so the music ducks under them.
            _mixBuffer ??= new byte[AUDIO_CHUNK_BYTES];
            pcm.AsSpan(0, count).CopyTo(_mixBuffer);
            if (_voiceMixer is { } voices)
            {
                await voices.MixAsync(_mixBuffer, count, token);
            }

            if (_mixer is { } mixer)
            {
                await mixer.MixAsync(_mixBuffer, count, token);
            }

            pcm = _mixBuffer;
        }

        Feed(audio, pcm, count);
    }

    private void Feed(IPcmOutput audio, byte[] pcm, int count)
    {
        audio.Write(pcm, 0, count);
        if (audio.BufferedMs >= PREBUFFER_MS)
        {
            StartAudio(audio);
        }
    }

    private void StartAudio(IPcmOutput audio)
    {
        if (_audioPlaying)
        {
            return;
        }

        _audioPlaying = true;
        audio.Play();
    }

    /// <summary>The speaker's clock, or once it is lost, the wall clock carrying on from the last moment heard.</summary>
    private double SpeakerPlayedMs(IPcmOutput audio)
    {
        lock (_speakerGate)
        {
            if (_speakerLostAt == NOT_STARTED)
            {
                var played = audio.PlayedMs;
                var reason = audio.IsFaulted ? "the device failed" : IsStalled(audio, played) ? "the device stopped playing" : null;
                if (reason == null)
                {
                    return played;
                }

                _speakerLostAtMs = played;
                _speakerLostAt = _time.GetTimestamp();
                _log.Warn($"Mp4Playback - Speaker lost; carrying on without sound. PlayedMs={(long)played} Reason={reason}");
            }

            return _speakerLostAtMs + _time.GetElapsedTime(_speakerLostAt).TotalMilliseconds;
        }
    }

    /// <summary>
    /// True when the speaker has had sound to play for <see cref="STALL_MS"/> and played none of it. A speaker waiting
    /// on the decoder (nothing buffered) or not yet started is not stalled.
    /// </summary>
    private bool IsStalled(IPcmOutput audio, double played)
    {
        var now = _time.GetTimestamp();
        if (!_audioPlaying || played != _lastHeardMs || audio.BufferedMs <= 0)
        {
            _lastHeardMs = played;
            _lastHeardAt = now;
            return false;
        }

        return _time.GetElapsedTime(_lastHeardAt, now).TotalMilliseconds >= STALL_MS;
    }

    /// <summary>True once the speaker has been given up on; checks it first, so the sound decoder stops even unwatched.</summary>
    private bool SpeakerLost()
    {
        if (_audio is not { } audio)
        {
            return false;
        }

        _ = SpeakerPlayedMs(audio);
        lock (_speakerGate)
        {
            return _speakerLostAt != NOT_STARTED;
        }
    }

    /// <summary>How fast <paramref name="segment"/> plays: the speed chosen, times its own when it is sped up.</summary>
    private double RateOf(TimeRange segment) => Speed * PlaybackSegments.FactorOf(segment, _request.SpedUp);

    private void MarkWallClockStarted() => Interlocked.CompareExchange(ref _wallStartedAt, _time.GetTimestamp(), NOT_STARTED);
}
