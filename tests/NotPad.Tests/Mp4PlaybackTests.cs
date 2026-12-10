using System.Collections.Concurrent;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Playing an MP4 in the editor: which source moments play from a playhead (cuts skipped), the preview frame size,
/// and real streaming of pictures and sound from synthetic clips.
/// </summary>
public sealed class Mp4PlaybackTests
{
    private const int CLIP_SECONDS = 3;
    private const int FRAME_WAIT_MS = 10_000;
    private const int MISSING_FRAME_WAIT_MS = 1_500;
    private const int MAX_TICKS = 100;

    [Fact]
    public void Segments_FromInsideAKeptPart_PlayTheRestOfItThenEveryLaterPart()
    {
        var edits = EditDecisionList.Whole(6_000).Cut(1_000, 2_000).Cut(4_000, 5_000);

        var segments = PlaybackSegments.From(edits, 500);

        Assert.Equal([new TimeRange(500, 1_000), new TimeRange(2_000, 4_000), new TimeRange(5_000, 6_000)], segments);
        Assert.Equal(3_500, PlaybackSegments.TotalMs(segments));
    }

    [Fact]
    public void Segments_FromACut_StartAtTheNextKeptPart()
    {
        var edits = EditDecisionList.Whole(6_000).Cut(1_000, 2_000);

        Assert.Equal([new TimeRange(2_000, 6_000)], PlaybackSegments.From(edits, 1_500));
        Assert.Empty(PlaybackSegments.From(edits, 6_000));
    }

    [Fact]
    public void SourceAt_CrossesACutInNoTimeAndEndsWithTheLastPart()
    {
        IReadOnlyList<TimeRange> segments = [new TimeRange(500, 1_000), new TimeRange(2_000, 3_000)];

        Assert.Equal(500, PlaybackSegments.SourceAt(segments, 0));
        Assert.Equal(999, PlaybackSegments.SourceAt(segments, 499));
        Assert.Equal(2_000, PlaybackSegments.SourceAt(segments, 500));
        Assert.Equal(2_250, PlaybackSegments.SourceAt(segments, 750));
        Assert.Null(PlaybackSegments.SourceAt(segments, 1_500));
    }

    [Fact]
    public void PreviewSize_ScalesDownToFitKeepingEvenSidesAndNeverUp()
    {
        Assert.Equal(new PreviewSize(960, 540), PreviewSize.Fit(1920, 1080));
        Assert.Equal(new PreviewSize(320, 240), PreviewSize.Fit(320, 240));
        Assert.Equal(new PreviewSize(540, 540), PreviewSize.Fit(2000, 2000));
        Assert.Equal(new PreviewSize(960, 412), PreviewSize.Fit(2561, 1099));
        Assert.Equal(PreviewSize.Fallback, PreviewSize.Fit(0, 0));
    }

    [Fact]
    public void SilenceMuted_ZeroesOnlyTheMutedSound_InEachChunkItFallsIn()
    {
        const int rate = 1_000;
        const int channels = 2;
        var frame = channels * sizeof(float);
        TimeRange segment = new(1_000, 2_000);
        IReadOnlyList<TimeRange> muted = [new TimeRange(1_200, 1_300), new TimeRange(1_900, 2_500)];

        // The segment's sound in two chunks of 500 ms each, at 1000 frames a second.
        var first = Enumerable.Repeat((byte)7, 500 * frame).ToArray();
        var second = Enumerable.Repeat((byte)7, 500 * frame).ToArray();
        Mp4Playback.SilenceMuted(first, 0, segment, muted, rate, channels, speed: 1);
        Mp4Playback.SilenceMuted(second, first.Length, segment, muted, rate, channels, speed: 1);

        Assert.All(first.AsSpan(0, 200 * frame).ToArray(), value => Assert.Equal(7, value));
        Assert.All(first.AsSpan(200 * frame, 100 * frame).ToArray(), value => Assert.Equal(0, value));
        Assert.All(first.AsSpan(300 * frame).ToArray(), value => Assert.Equal(7, value));
        Assert.All(second.AsSpan(0, 400 * frame).ToArray(), value => Assert.Equal(7, value));
        Assert.All(second.AsSpan(400 * frame).ToArray(), value => Assert.Equal(0, value));
    }

    [Fact]
    public void SilenceMuted_AtDoubleSpeed_ZeroesWhereThatSoundIsPlayed()
    {
        const int rate = 1_000;
        var frame = sizeof(float);
        var pcm = Enumerable.Repeat((byte)7, 500 * frame).ToArray();

        // [1400, 1600) of the source plays from 200 ms to 300 ms of the segment's 500 ms at double speed.
        Mp4Playback.SilenceMuted(pcm, 0, new TimeRange(1_000, 2_000), [new TimeRange(1_400, 1_600)], rate, 1, speed: 2);

        Assert.Equal(100 * frame, pcm.Count(value => value == 0));
        Assert.Equal(0, pcm[200 * frame]);
        Assert.Equal(7, pcm[(200 * frame) - 1]);
        Assert.Equal(7, pcm[300 * frame]);
    }
    [Fact]
    public void AudioBytes_AreWholeSampleFrames()
    {
        Assert.Equal(48_000 * 2 * 4, Mp4Playback.AudioBytesFor(1_000, 48_000, 2));
        Assert.Equal(0, Mp4Playback.AudioBytesFor(1_001, 44_100, 2) % (2 * 4));
    }

    [Fact]
    public void Arguments_AtAnotherSpeed_RetimeThePicturesAndTheSoundForThePlayedLength()
    {
        TimeRange segment = new(1_000, 3_000);
        var size = PreviewSize.Fit(160, 120);

        var video = Mp4Playback.VideoArguments("in.mp4", segment, size, 2);
        var audio = Mp4Playback.AudioArguments("in.mp4", segment, 48_000, 2, 0.5);

        Assert.StartsWith("setpts=(PTS-STARTPTS)/2,", video[video.ToList().IndexOf("-vf") + 1], StringComparison.Ordinal);
        Assert.Equal("1", video[video.ToList().IndexOf("-t") + 1]);
        Assert.Equal("atempo=0.5", audio[audio.ToList().IndexOf("-af") + 1]);
        Assert.Equal("4", audio[audio.ToList().IndexOf("-t") + 1]);

        // As recorded, nothing is retimed.
        Assert.DoesNotContain(Mp4Playback.AudioArguments("in.mp4", segment, 48_000, 2), argument => argument.StartsWith("atempo", StringComparison.Ordinal));
        var plain = Mp4Playback.VideoArguments("in.mp4", segment, size);
        Assert.DoesNotContain("setpts", plain[plain.ToList().IndexOf("-vf") + 1], StringComparison.Ordinal);
        Assert.Equal("2", plain[plain.ToList().IndexOf("-t") + 1]);
    }

    [Fact]
    public void Request_SpeedOutsideWhatTheDecodersTake_IsClamped()
    {
        Assert.Equal(Mp4Playback.MAX_SPEED, new Mp4PlaybackRequest("ffmpeg", "a.mp4", [], PreviewSize.Fallback, false, 8).ClampedSpeed);
        Assert.Equal(Mp4Playback.MIN_SPEED, new Mp4PlaybackRequest("ffmpeg", "a.mp4", [], PreviewSize.Fallback, false, 0.1).ClampedSpeed);
    }

    [Fact]
    public Task Stream_AtDoubleSpeed_CoversTwiceTheRecordingInTheSameTimeAsync() =>
        WithClipAsync(withAudio: false, async path =>
        {
            ManualTimeProvider time = new();
            IReadOnlyList<TimeRange> segments = [new TimeRange(0, 2_000)];
            using Mp4Playback playback = new(
                new Mp4PlaybackRequest(TestFfmpeg.Path!, path, segments, PreviewSize.Fit(160, 120), WithAudio: false, Speed: 2), null, time, NullLogSink.Instance);
            Assert.Equal(1_000, playback.TotalMs);
            playback.Start();

            List<PlaybackFrame> shown = [];
            for (var tick = 0; tick < MAX_TICKS && !playback.IsEnded; tick++)
            {
                if (await NextFrameAsync(playback) is { } frame)
                {
                    shown.Add(frame);
                    playback.ReturnFrame(frame);
                }

                time.Advance(TimeSpan.FromMilliseconds(Mp4Playback.FRAME_MS));
            }

            // A second of played pictures, thirty a second, stepping two thirtieths of a second through the recording.
            Assert.InRange(shown.Count, 26, 32);
            Assert.Contains(shown, frame => frame.SourceMs >= 1_800);
            Assert.All(shown, frame => Assert.Equal(frame.PlayedMs * 2, frame.SourceMs, 3));
            Assert.True(playback.IsEnded);
        });

    [Fact]
    public Task Stream_SkipsTheCutAndPlaysEachKeptPictureInTurnAsync() =>
        WithClipAsync(withAudio: false, async path =>
        {
            ManualTimeProvider time = new();
            IReadOnlyList<TimeRange> segments = [new TimeRange(0, 1_000), new TimeRange(2_000, 3_000)];
            var size = PreviewSize.Fit(160, 120);
            using Mp4Playback playback = new(new Mp4PlaybackRequest(TestFfmpeg.Path!, path, segments, size, WithAudio: false), null, time, NullLogSink.Instance);
            playback.Start();

            List<PlaybackFrame> shown = [];
            for (var tick = 0; tick < MAX_TICKS && !playback.IsEnded; tick++)
            {
                // A span's last picture or two can be missing at the very end of the file; time moves on regardless.
                if (await NextFrameAsync(playback) is { } frame)
                {
                    shown.Add(frame);
                    Assert.True(frame.Pixels.Length >= size.FrameBytes);
                    playback.ReturnFrame(frame);
                }

                time.Advance(TimeSpan.FromMilliseconds(Mp4Playback.FRAME_MS));
            }

            // Thirty pictures a second of each kept second, none from the cut second between them.
            Assert.InRange(shown.Count, 54, 62);
            Assert.DoesNotContain(shown, frame => frame.SourceMs >= 1_000 && frame.SourceMs < 2_000);
            Assert.Contains(shown, frame => frame.SourceMs >= 2_000);
            Assert.Equal(shown.OrderBy(frame => frame.PlayedMs).Select(frame => frame.PlayedMs), shown.Select(frame => frame.PlayedMs));
            Assert.True(playback.IsEnded);
            Assert.Null(playback.SourcePositionMs);
        });

    [Fact]
    public Task Stream_Sound_IsExactlyTheKeptLengthAndDrivesTheClockAsync() =>
        WithClipAsync(withAudio: true, async path =>
        {
            CollectingOutput speaker = new();
            IReadOnlyList<TimeRange> segments = [new TimeRange(250, 1_000), new TimeRange(2_000, 2_600)];
            using Mp4Playback playback = new(
                new Mp4PlaybackRequest(TestFfmpeg.Path!, path, segments, PreviewSize.Fit(160, 120), WithAudio: true), speaker, TimeProvider.System, NullLogSink.Instance);
            Assert.True(playback.HasSound);
            playback.Start();

            var expected = Mp4Playback.AudioBytesFor(750, speaker.SampleRate, speaker.Channels)
                + Mp4Playback.AudioBytesFor(600, speaker.SampleRate, speaker.Channels);
            await WaitUntilAsync(() => speaker.Written >= expected && speaker.IsPlaying);

            Assert.Equal(expected, speaker.Written);
            Assert.True(speaker.HeardSound);
            Assert.True(playback.IsEnded);
        });

    [Fact]
    public Task Stream_FileWithoutSound_StillPlaysToTheEndOnSilenceAsync() =>
        WithClipAsync(withAudio: false, async path =>
        {
            CollectingOutput speaker = new();
            IReadOnlyList<TimeRange> segments = [new TimeRange(0, 400)];
            using Mp4Playback playback = new(
                new Mp4PlaybackRequest(TestFfmpeg.Path!, path, segments, PreviewSize.Fit(160, 120), WithAudio: true), speaker, TimeProvider.System, NullLogSink.Instance);
            playback.Start();

            await WaitUntilAsync(() => playback.IsEnded);

            Assert.Equal(Mp4Playback.AudioBytesFor(400, speaker.SampleRate, speaker.Channels), speaker.Written);
            Assert.False(speaker.HeardSound);
        });

    [Fact]
    public Task Stream_FileWithoutSound_WithMusic_PlaysTheMusicAsync() =>
        WithClipAsync(withAudio: false, async path =>
        {
            var music = Path.Combine(Path.GetDirectoryName(path)!, "music.wav");
            var made = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path!,
                FfmpegProcess.Quiet("-y", "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000", "-t", "1", music),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(made.Succeeded, made.StderrTail);

            CollectingOutput speaker = new();
            BackgroundMusic song = new(music, "music.wav", 1_000, Volume: 1, FadeInMs: 0, FadeOutMs: 0);
            Mp4PlaybackRequest request = new(TestFfmpeg.Path!, path, [new TimeRange(0, 600)], PreviewSize.Fit(160, 120), WithAudio: true)
            {
                SourceHasSound = false,
                Music = new PlaybackMusic(song, 200, 600)
            };
            using Mp4Playback playback = new(request, speaker, TimeProvider.System, NullLogSink.Instance);
            playback.Start();

            await WaitUntilAsync(() => playback.IsEnded);

            Assert.Equal(Mp4Playback.AudioBytesFor(600, speaker.SampleRate, speaker.Channels), speaker.Written);
            Assert.True(speaker.HeardSound);
        });

    [Fact]
    public Task Stream_PastTheVideosEnd_PlaysTheMusicOverSilence_ForTheTailsLengthAsync() =>
        WithClipAsync(withAudio: false, async path =>
        {
            var music = Path.Combine(Path.GetDirectoryName(path)!, "music.wav");
            var made = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path!,
                FfmpegProcess.Quiet("-y", "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000", "-t", "3", music),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(made.Succeeded, made.StderrTail);

            // No spans at all: only the 800 ms past a video's end at 2.0 s of a 2.8 s result, the music heard over it.
            CollectingOutput speaker = new();
            BackgroundMusic song = new(music, "music.wav", 3_000, Volume: 1, FadeInMs: 0, FadeOutMs: 0);
            Mp4PlaybackRequest request = new(TestFfmpeg.Path!, path, [], PreviewSize.Fit(160, 120), WithAudio: true)
            {
                SourceHasSound = false,
                Music = new PlaybackMusic(song, 2_000, 2_800),
                TailMs = 800
            };
            using Mp4Playback playback = new(request, speaker, TimeProvider.System, NullLogSink.Instance);
            Assert.Equal(800, playback.TotalMs);
            playback.Start();

            await WaitUntilAsync(() => playback.IsEnded);

            Assert.Equal(Mp4Playback.AudioBytesFor(800, speaker.SampleRate, speaker.Channels), speaker.Written);
            Assert.True(speaker.HeardSound);
        });

    [Fact]
    public Task Stream_Disposed_StopsTheSpeakerAndDropsQueuedPicturesAsync() =>
        WithClipAsync(withAudio: true, async path =>
        {
            CollectingOutput speaker = new();
            Mp4Playback playback = new(
                new Mp4PlaybackRequest(TestFfmpeg.Path!, path, [new TimeRange(0, 3_000)], PreviewSize.Fit(160, 120), WithAudio: true),
                speaker,
                TimeProvider.System,
                NullLogSink.Instance);
            playback.Start();
            await WaitUntilAsync(() => speaker.Written > 0);

            playback.Dispose();

            Assert.True(speaker.IsDisposed);
            Assert.False(playback.TryTakeFrame(out _));
        });

    [Fact]
    public void SpeakerFailingMidPlay_ClockCarriesOnFromWhatWasHeardOnTheWallClock()
    {
        ManualTimeProvider time = new();
        WarningLog log = new();
        StuckOutput speaker = new() { Played = 400 };
        using Mp4Playback playback = new(
            new Mp4PlaybackRequest("ffmpeg", "missing.mp4", [new TimeRange(0, 3_000)], PreviewSize.Fit(160, 120), WithAudio: true), speaker, time, log);
        Assert.Equal(400, playback.PlayedMs, 1);
        Assert.True(playback.HasSound);

        speaker.IsFaulted = true;
        Assert.Equal(400, playback.PlayedMs, 1);
        time.Advance(TimeSpan.FromMilliseconds(300));
        Assert.Equal(700, playback.PlayedMs, 1);
        time.Advance(TimeSpan.FromMilliseconds(2_400));

        Assert.True(playback.IsEnded);
        Assert.False(playback.HasSound);
        Assert.Single(log.Warnings, warning => warning.Contains("Speaker lost", StringComparison.Ordinal));
    }

    [Fact]
    public Task Stream_SpeakerThatStopsPlaying_DoesNotStallThePictureAsync() =>
        WithClipAsync(withAudio: true, async path =>
        {
            ManualTimeProvider time = new();
            WarningLog log = new();
            StuckOutput speaker = new() { Buffered = 2_000 };
            using Mp4Playback playback = new(
                new Mp4PlaybackRequest(TestFfmpeg.Path!, path, [new TimeRange(0, 3_000)], PreviewSize.Fit(160, 120), WithAudio: true), speaker, time, log);
            playback.Start();
            await WaitUntilAsync(() => speaker.IsPlaying);

            // The device holds two seconds of sound and plays none of it.
            Assert.Equal(0, playback.PlayedMs, 1);
            time.Advance(TimeSpan.FromMilliseconds(Mp4Playback.STALL_MS / 2));
            Assert.Equal(0, playback.PlayedMs, 1);
            Assert.Empty(log.Warnings);
            time.Advance(TimeSpan.FromMilliseconds(Mp4Playback.STALL_MS));
            Assert.Equal(0, playback.PlayedMs, 1);

            // Lost: from here time runs on the wall clock, and the pictures with it.
            time.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Equal(500, playback.PlayedMs, 1);
            Assert.Equal(500, playback.SourcePositionMs!.Value, 1);
            Assert.False(playback.HasSound);
            Assert.Single(log.Warnings);
        });

    private static async Task<PlaybackFrame?> NextFrameAsync(Mp4Playback playback)
    {
        for (var waited = 0; waited < MISSING_FRAME_WAIT_MS; waited += 5)
        {
            if (playback.TryTakeFrame(out var frame))
            {
                return frame;
            }

            if (playback.IsEnded)
            {
                return null;
            }

            await Task.Delay(5);
        }

        return null;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var waited = 0; waited < FRAME_WAIT_MS && !condition(); waited += 10)
        {
            await Task.Delay(10);
        }

        Assert.True(condition(), "Playback did not reach the expected state in time.");
    }

    private static async Task WithClipAsync(bool withAudio, Func<string, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var path = Path.Combine(directory, "rec.mp4");
            await TestFfmpeg.MakeClipAsync(path, CLIP_SECONDS, 160, 120, 30, withAudio, fragmented: false, CancellationToken.None);
            await body(path);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    /// <summary>A speaker whose clock and buffer the test sets: it plays nothing unless told to.</summary>
    private sealed class StuckOutput : IPcmOutput
    {
        private bool _written;

        public int SampleRate => 8_000;

        public int Channels => 1;

        public double Buffered { get; set; }

        /// <summary>Empty until something is written, then <see cref="Buffered"/>: a device that takes sound in and keeps it.</summary>
        public double BufferedMs => Volatile.Read(ref _written) ? Buffered : 0;

        public double Played { get; set; }

        public double PlayedMs => Played;

        public bool IsFaulted { get; set; }

        public float Volume { get; set; } = 1;

        public bool IsPlaying { get; private set; }

        public void Write(byte[] pcm, int offset, int count) => Volatile.Write(ref _written, true);

        public void Play() => IsPlaying = true;

        public void Dispose()
        {
        }
    }

    private sealed class WarningLog : ILogSink
    {
        private readonly ConcurrentQueue<string> _warnings = new();

        public IReadOnlyCollection<string> Warnings => _warnings;

        public void Info(string message)
        {
        }

        public void Warn(string message) => _warnings.Enqueue(message);

        public void Error(string message, Exception? exception = null)
        {
        }
    }

    /// <summary>A speaker that plays everything at once: written is heard, so the clock is how much went in.</summary>
    private sealed class CollectingOutput : IPcmOutput
    {
        private const double BYTES_PER_MS = 8_000 * 4 / 1_000d;
        private long _written;

        public int SampleRate => 8_000;

        public int Channels => 1;

        public double BufferedMs => 0;

        public double PlayedMs => IsPlaying ? Written / BYTES_PER_MS : 0;

        public bool IsFaulted => false;

        public float Volume { get; set; } = 1;

        public long Written => Interlocked.Read(ref _written);

        public bool IsPlaying { get; private set; }

        public bool IsDisposed { get; private set; }

        /// <summary>True once any written sample was louder than silence.</summary>
        public bool HeardSound { get; private set; }

        public void Write(byte[] pcm, int offset, int count)
        {
            for (var index = offset; index + 4 <= offset + count; index += 4)
            {
                HeardSound |= Math.Abs(BitConverter.ToSingle(pcm, index)) > 0.01f;
            }

            Interlocked.Add(ref _written, count);
        }

        public void Play() => IsPlaying = true;

        public void Dispose() => IsDisposed = true;
    }
}
