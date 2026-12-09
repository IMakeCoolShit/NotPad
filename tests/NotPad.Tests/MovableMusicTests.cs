using System.Globalization;
using System.Runtime.InteropServices;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Core.Recording.Editing.Sound;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Music on A2 moved and trimmed like a clip in any major editor: it starts where it was moved to, plays from where its
/// start was trimmed and stops where its end was, in the layout, in playback (the mixer) and in the save alike; and an
/// edit kept before music could move loads as it was, under the whole video from the start.
/// </summary>
public sealed class MovableMusicTests
{
    private const int CLIP_SECONDS = 3;
    private const int MUSIC_MS = 1_200;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int SAMPLE_RATE = 48_000;
    private const int CHANNELS = 2;
    private const long STARTS_MS = 1_000;
    private const long PLAYS_MS = 1_500;
    private const float HEARD = 0.05f;
    private const float SILENT = 0.01f;
    private const int MIX_CHUNK_FRAMES = 1_024;

    [Fact]
    public void Music_LeftAsItWas_PlaysUnderTheWholeVideo_FromTheStart()
    {
        BackgroundMusic music = new("song.mp3", "song.mp3", 2_000);

        Assert.False(music.IsPlacedOrTrimmed);
        Assert.Equal(new TimeRange(0, 10_000), music.InResult(10_000));
        Assert.Equal(500, music.MusicMsAt(2_500));
        Assert.DoesNotContain("adelay", music.Filters(10_000), StringComparison.Ordinal);
        Assert.StartsWith("atrim=end=", music.Filters(10_000), StringComparison.Ordinal);
    }

    [Fact]
    public void Music_MovedAndTrimmed_IsHeardOnlyOverItsStretch_FromWhereItsStartWasTrimmed()
    {
        BackgroundMusic music = new("song.mp3", "song.mp3", 2_000, Volume: 1, FadeInMs: 0, FadeOutMs: 0, AtResultMs: 2_000, FromMs: 500, PlayMs: 3_000);

        Assert.True(music.IsPlacedOrTrimmed);
        Assert.Equal(new TimeRange(2_000, 5_000), music.InResult(10_000));
        Assert.Equal(0, music.GainAt(1_999, 10_000));
        Assert.Equal(1, music.GainAt(2_000, 10_000));
        Assert.Equal(1, music.GainAt(4_999, 10_000));
        Assert.Equal(0, music.GainAt(5_001, 10_000));
        Assert.Equal(500, music.MusicMsAt(2_000));
        Assert.Equal(0, music.MusicMsAt(3_500));
        Assert.True(music.LoopsFor(10_000));

        var filters = music.Filters(10_000);
        Assert.Contains($"atrim=start={FfmpegProcess.Seconds(500)}:end={FfmpegProcess.Seconds(3_500)}", filters, StringComparison.Ordinal);
        Assert.Contains("adelay=delays=2000:all=1", filters, StringComparison.Ordinal);
        Assert.EndsWith($"apad=whole_dur={FfmpegProcess.Seconds(10_000)}", filters, StringComparison.Ordinal);

        // Fades come in and go at its own ends, not the video's.
        var faded = music with { FadeInMs = 1_000, FadeOutMs = 1_000 };
        Assert.Equal(0.5, faded.GainAt(2_500, 10_000), 3);
        Assert.Equal(0.5, faded.GainAt(4_500, 10_000), 3);
        Assert.Equal(1, faded.GainAt(3_500, 10_000), 3);
    }

    [Fact]
    public void Music_MovedAndTrimmed_StaysInTheVideo_AndItsStartNeverBeforeTheSongsOwn()
    {
        BackgroundMusic music = new("song.mp3", "song.mp3", 2_000);

        var moved = music.MovedTo(4_000, 10_000);
        Assert.Equal((4_000L, 0L, 0L), (moved.AtResultMs, moved.FromMs, moved.PlayMs));
        Assert.Equal(new TimeRange(4_000, 10_000), moved.InResult(10_000));
        Assert.Equal(10_000 - BackgroundMusic.MIN_LENGTH_MS, music.MovedTo(20_000, 10_000).AtResultMs);
        Assert.Equal(0, music.MovedTo(-500, 10_000).AtResultMs);

        // The end trimmed in; then the start: the song stays where it was in time.
        var ended = moved.TrimmedTo(4_000, 7_000, 10_000);
        Assert.Equal((4_000L, 0L, 3_000L), (ended.AtResultMs, ended.FromMs, ended.PlayMs));
        var started = ended.TrimmedTo(5_000, 7_000, 10_000);
        Assert.Equal((5_000L, 1_000L, 2_000L), (started.AtResultMs, started.FromMs, started.PlayMs));
        Assert.Equal(1_000, started.MusicMsAt(5_000));

        // Dragged back out, the start stops at the song's own start; the end taken to the video's end plays on to it.
        Assert.Equal(4_000, started.TrimmedTo(1_000, 7_000, 10_000).AtResultMs);
        Assert.Equal(0, started.TrimmedTo(5_000, 10_000, 10_000).PlayMs);

        // A moved clip of music keeps its length, inside the video.
        Assert.Equal(7_000, ended.MovedTo(9_000, 10_000).AtResultMs);
    }

    [Fact]
    public void Layout_PutsTheMusicWhereItPlays_WithItsSeamsWhereTheSongStartsOver()
    {
        BackgroundMusic music = new("song.mp3", "Song", 2_000, AtResultMs: 1_000, FromMs: 500, PlayMs: 5_000);
        var layout = SequenceLayout.Build(EditDecisionList.Whole(10_000).WithMusic(music), new SequenceLayoutOptions("Recording", []));

        var item = Assert.Single(layout.ItemsOn(SequenceTrackKind.Music));
        Assert.Equal(new TimeRange(1_000, 6_000), item.Result);
        Assert.Equal([2_500L, 4_500L], layout.LoopSeamsMs);
    }

    [Fact]
    public async Task KeptEdit_FromBeforeMusicCouldMove_LoadsUnderTheWholeVideoAsAlwaysAsync()
    {
        var root = Directory.CreateTempSubdirectory("notpad-music-").FullName;
        try
        {
            EditProjectStore store = new(root, NullLogSink.Instance);
            var sourceId = Guid.NewGuid();
            BackgroundMusic music = new("song.mp3", "song.mp3", 2_000, Volume: 0.5);
            await store.SaveAsync(sourceId, EditDecisionList.Whole(10_000).WithMusic(music), CancellationToken.None);

            // The project as it was written before music had a place: no AtResultMs, FromMs or PlayMs.
            string[] newer = ["\"AtResultMs\"", "\"FromMs\"", "\"PlayMs\""];
            var path = Path.Combine(store.FolderFor(sourceId), "project.json");
            var lines = (await File.ReadAllLinesAsync(path)).Where(line => !newer.Any(name => line.Contains(name, StringComparison.Ordinal))).ToList();
            await File.WriteAllLinesAsync(path, lines);
            Assert.DoesNotContain("AtResultMs", await File.ReadAllTextAsync(path), StringComparison.Ordinal);

            var loaded = await store.LoadAsync(sourceId, 10_000, CancellationToken.None);

            Assert.Equal(music, loaded?.Music);
            Assert.False(loaded!.Music!.IsPlacedOrTrimmed);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public Task Save_MovedAndTrimmedMusic_StartsAtItsPlace_AndStopsWhereTrimmed_AsPlaybackHearsItAsync() =>
        WithFilesAsync(async (clip, musicPath, directory) =>
        {
            BackgroundMusic music = new(musicPath, "music.wav", MUSIC_MS, Volume: 1, FadeInMs: 0, FadeOutMs: 0, AtResultMs: STARTS_MS, FromMs: 200, PlayMs: PLAYS_MS);
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000).WithMusic(music);
            var saved = Path.Combine(directory, "saved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

            var result = await cutter.CutAsync(TestFfmpeg.Path!, clip, edits, new VideoSaveOptions(SaveQuality.Balanced), saved, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            var peaks = await AudioPeakReader.ReadAsync(TestFfmpeg.Path!, saved, CLIP_SECONDS * 1_000, NullLogSink.Instance, CancellationToken.None);
            Assert.Equal(AudioPeaksOutcome.Read, peaks.Outcome);
            var save = peaks.Peaks!;
            Assert.True(save.Between(100, STARTS_MS - 100).Maximum < SILENT, "Music before it starts.");
            Assert.True(save.Between(STARTS_MS + 100, STARTS_MS + PLAYS_MS - 100).Maximum > HEARD, "No music where it plays.");
            Assert.True(save.Between(STARTS_MS + PLAYS_MS + 100, (CLIP_SECONDS * 1_000) - 100).Maximum < SILENT, "Music after it was trimmed.");

            // Playback mixes the same: silent, then the music over the same stretch, then silent again.
            var preview = await MixAsync(music, edits.ResultDurationMs, startResultMs: 0);
            Assert.True(Loudest(preview, 100, STARTS_MS - 100) < SILENT, "Playback hears music before it starts.");
            Assert.True(Loudest(preview, STARTS_MS + 100, STARTS_MS + PLAYS_MS - 100) > HEARD, "Playback misses the music.");
            Assert.True(Loudest(preview, STARTS_MS + PLAYS_MS + 100, (CLIP_SECONDS * 1_000) - 100) < SILENT, "Playback hears music after its end.");
            for (var fromMs = 0L; fromMs < CLIP_SECONDS * 1_000; fromMs += 100)
            {
                // Away from the edges, every tenth of a second is heard in both or in neither.
                if (Math.Abs(fromMs - STARTS_MS) < 150 || Math.Abs(fromMs - (STARTS_MS + PLAYS_MS)) < 150)
                {
                    continue;
                }

                Assert.Equal(save.Between(fromMs + 20, fromMs + 80).Maximum > HEARD, Loudest(preview, fromMs + 20, fromMs + 80) > HEARD);
            }

            // Playing from inside the music's stretch, it is heard straight away.
            var fromInside = await MixAsync(music, edits.ResultDurationMs, startResultMs: STARTS_MS + 500);
            Assert.True(Loudest(fromInside, 50, 500) > HEARD);
        });

    [Fact]
    public void Mixer_ReadsNoMusic_UntilPlaybackReachesWhereItStarts()
    {
        BackgroundMusic music = new("song.wav", "song.wav", 2_000, AtResultMs: 1_000, FromMs: 300);
        PlaybackMusic playing = new(music, 250, 10_000);

        var arguments = MusicMixer.Arguments(playing, SAMPLE_RATE, CHANNELS, 1);
        Assert.Equal(FfmpegProcess.Seconds(300), arguments[arguments.ToList().IndexOf("-ss") + 1]);
        using MusicMixer mixer = new("no-ffmpeg-here", playing, SAMPLE_RATE, CHANNELS, 1, NullLogSink.Instance);
        Assert.Equal(SAMPLE_RATE * 3 / 4, mixer.LeadFrames(0, SAMPLE_RATE));
        Assert.Equal(0, mixer.LeadFrames(SAMPLE_RATE, SAMPLE_RATE));
    }

    /// <summary>What playback mixes into silence over the whole result, from <paramref name="startResultMs"/>, in chunks as the speaker takes them.</summary>
    private static async Task<float[]> MixAsync(BackgroundMusic music, long resultDurationMs, long startResultMs)
    {
        var frames = (int)((resultDurationMs - startResultMs) * SAMPLE_RATE / 1_000);
        List<float> mixed = new(frames * CHANNELS);
        using MusicMixer mixer = new(TestFfmpeg.Path!, new PlaybackMusic(music, startResultMs, resultDurationMs), SAMPLE_RATE, CHANNELS, 1, NullLogSink.Instance);
        var chunk = new byte[MIX_CHUNK_FRAMES * CHANNELS * sizeof(float)];
        for (var done = 0; done < frames; done += MIX_CHUNK_FRAMES)
        {
            Array.Clear(chunk);
            await mixer.MixAsync(chunk, chunk.Length, CancellationToken.None);
            mixed.AddRange(MemoryMarshal.Cast<byte, float>(chunk).ToArray());
        }

        return [.. mixed];
    }

    /// <summary>The loudest sample of <paramref name="pcm"/> between <paramref name="fromMs"/> and <paramref name="toMs"/> of it.</summary>
    private static float Loudest(float[] pcm, long fromMs, long toMs)
    {
        var first = (int)(fromMs * SAMPLE_RATE / 1_000) * CHANNELS;
        var last = Math.Min(pcm.Length, (int)(toMs * SAMPLE_RATE / 1_000) * CHANNELS);
        var loudest = 0f;
        for (var index = first; index < last; index++)
        {
            loudest = Math.Max(loudest, Math.Abs(pcm[index]));
        }

        return loudest;
    }

    private static async Task WithFilesAsync(Func<string, string, string, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var clip = Path.Combine(directory, "clip.mp4");
            await TestFfmpeg.MakeClipAsync(clip, CLIP_SECONDS, WIDTH, HEIGHT, 30, withAudio: false, fragmented: false, CancellationToken.None);
            var music = Path.Combine(directory, "music.wav");
            var run = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path!,
                FfmpegProcess.Quiet(
                    "-y", "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000", "-t", (MUSIC_MS / 1_000d).ToString(CultureInfo.InvariantCulture), music),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(run.Succeeded, run.StderrTail);
            await body(clip, music, directory);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
