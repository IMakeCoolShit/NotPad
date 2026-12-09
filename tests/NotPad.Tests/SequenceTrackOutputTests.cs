using System.Globalization;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The track headers' eye and mute, and the ruler's markers, in the edit: a hidden or muted track is left out of what
/// is played and saved alike (<see cref="EditDecisionList.ForOutput"/>), markers change nothing that is, and both are
/// kept with the edit as optional fields, so an edit kept before them loads as it was and an older NotPad still reads
/// one kept now.
/// </summary>
public sealed class SequenceTrackOutputTests
{
    private const long DURATION_MS = 10_000;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int CLIP_SECONDS = 3;
    private const int BRIGHT = 230;

    private static readonly Caption _caption = new(Guid.NewGuid(), "Hello there", CaptionPlacement.Bottom, CaptionSize.Large, new TimeRange(1_000, 2_000));
    private static readonly HiddenArea _hidden = new(Guid.NewGuid(), new PictureRect(0.1, 0.1, 0.2, 0.2), HideStyle.Solid, new TimeRange(0, 3_000));
    private static readonly BackgroundMusic _music = new("song.mp3", "song.mp3", 2_000);
    private static readonly VoiceOver _voice = new(Guid.NewGuid(), "voice.wav", "voice.wav", 1_000, 500);

    [Fact]
    public void ForOutput_NothingHidden_IsTheEditItself()
    {
        var edits = Everything();

        Assert.Same(edits, edits.ForOutput());
        Assert.Equal(SequenceTrack.None, edits.Silenced);
    }

    [Fact]
    public void ForOutput_LeavesOutEachHiddenOrMutedTrack_AndKeepsTheRest()
    {
        var edits = Everything();

        var noText = edits.WithSilenced(SequenceTrack.Text).ForOutput();
        Assert.Empty(noText.Looks.Captions);
        Assert.Single(noText.Looks.Hidden);
        Assert.Equal(_music, noText.Music);

        var noEffects = edits.WithSilenced(SequenceTrack.Effects).ForOutput();
        Assert.Empty(noEffects.Looks.Hidden);
        Assert.Single(noEffects.Looks.Captions);

        var silent = edits.WithSilenced(SequenceTrack.RecordingSound | SequenceTrack.Music | SequenceTrack.Voice).ForOutput();
        Assert.Equal([new TimeRange(0, DURATION_MS)], silent.Muted);
        Assert.Null(silent.Music);
        Assert.Empty(silent.Voices);
        Assert.Single(silent.Looks.Captions);

        // What is played is the same length, and itself hides nothing more: the output is the plain edit.
        Assert.Equal(edits.ResultDurationMs, silent.ResultDurationMs);
        Assert.Equal(SequenceTrack.None, silent.Silenced);
        Assert.Empty(silent.Markers);

        // The edit keeps every clip, ready to be shown or heard again.
        var hidden = edits.WithSilenced(SequenceTrack.Text | SequenceTrack.Music);
        Assert.Single(hidden.Looks.Captions);
        Assert.Equal(_music, hidden.Music);
        Assert.Equal(edits.Silenced, hidden.WithSilenced(SequenceTrack.None).Silenced);
    }

    [Fact]
    public void Silenced_IsAChange_AndMarkersAreNot_ButEachIsAnUndoStep()
    {
        var whole = EditDecisionList.Whole(DURATION_MS);

        Assert.True(whole.WithSilenced(SequenceTrack.Music).HasChanges);
        Assert.False(whole.WithSilenced(SequenceTrack.Music).IsSameEdit(whole));

        var marked = whole.WithMarker(new TimelineMarker(Guid.NewGuid(), 4_000, "Marker 1"));
        Assert.False(marked.HasChanges);
        Assert.False(marked.IsSameEdit(whole));
        Assert.Same(marked, marked.WithoutMarker(Guid.NewGuid()));
        Assert.True(marked.WithoutMarker(marked.Markers[0].Id).IsSameEdit(whole));
    }

    [Fact]
    public void Markers_StayOnTheirMomentThroughEdits_AndInsideTheSource()
    {
        TimelineMarker marker = new(Guid.NewGuid(), 6_000, "Marker 1");
        var edits = EditDecisionList.Whole(DURATION_MS).WithMarker(marker).WithMarker(marker with { Id = Guid.NewGuid(), AtMs = 50_000 });

        Assert.Equal([6_000L, DURATION_MS], edits.Markers.Select(kept => kept.AtMs));

        // Cutting before it moves it earlier in the result, not in the recording; every edit carries it.
        var cut = edits.Cut(1_000, 3_000).SpeedUp(7_000, 8_000, 2).WithMusic(_music).WithVoice(_voice).Split(5_000);
        Assert.Equal(marker, cut.Markers[0]);
        Assert.Equal(4_000, cut.ToResultMs(marker.AtMs));

        // A clip taken away takes the markers on it, and those after it move back with the rest.
        var withClip = EditDecisionList.Whole(DURATION_MS).WithClip(Guid.NewGuid(), "clip", "clip.mp4", ClipKind.Video, 2_000);
        var clip = withClip.Clips[0];
        var onAndAfter = withClip
            .WithMarker(new TimelineMarker(Guid.NewGuid(), DURATION_MS + 500, "On the clip"))
            .WithMarker(new TimelineMarker(Guid.NewGuid(), 2_000, "Before it"));
        var without = onAndAfter.WithoutClip(clip.Id);
        Assert.Equal(["Before it"], without.Markers.Select(kept => kept.Name));
    }

    [Fact]
    public void ToResultMsAtCut_AMomentCutAway_StandsAtTheCut_AndAtTheEndOnceNothingFollows()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).Cut(1_000, 2_000).Cut(DURATION_MS - 1_000, DURATION_MS);

        Assert.Equal(500, edits.ToResultMsAtCut(500));
        Assert.Equal(1_000, edits.ToResultMsAtCut(1_500));
        Assert.Equal(DURATION_MS - 2_000, edits.ToResultMsAtCut(DURATION_MS - 500));
        Assert.Null(edits.ToResultMs(1_500));
    }

    [Fact]
    public void Parts_KeepSilencedAndMarkers_AndAnEditFromBeforeThemHasNone()
    {
        var edits = Everything().WithSilenced(SequenceTrack.Effects | SequenceTrack.Voice).WithMarker(new TimelineMarker(Guid.NewGuid(), 2_500, "Here"));

        var again = EditDecisionList.FromParts(edits.ToParts());

        Assert.True(again.IsSameEdit(edits));
        Assert.Equal(SequenceTrack.Effects | SequenceTrack.Voice, again.Silenced);
        Assert.Equal(edits.Markers, again.Markers);

        var older = EditDecisionList.FromParts(edits.ToParts() with { Silenced = SequenceTrack.None, Markers = null });
        Assert.Equal(SequenceTrack.None, older.Silenced);
        Assert.Empty(older.Markers);
    }

    [Fact]
    public async Task KeptEdit_WithTracksAndMarkers_LoadsThem_AndOldAndNewFilesBothLoadAsync()
    {
        var root = Directory.CreateTempSubdirectory("notpad-tracks-").FullName;
        try
        {
            EditProjectStore store = new(root, NullLogSink.Instance);
            var sourceId = Guid.NewGuid();
            var path = Path.Combine(store.FolderFor(sourceId), "project.json");

            // An edit with neither is written exactly as before them: no new members at all.
            var plain = EditDecisionList.Whole(DURATION_MS).Cut(1_000, 2_000).WithLooks(PictureLooks.None.WithCaption(_caption));
            await store.SaveAsync(sourceId, plain, CancellationToken.None);
            var plainJson = await File.ReadAllTextAsync(path);
            Assert.DoesNotContain("\"Silenced\"", plainJson, StringComparison.Ordinal);
            Assert.DoesNotContain("\"Markers\"", plainJson, StringComparison.Ordinal);
            Assert.True((await store.LoadAsync(sourceId, DURATION_MS, CancellationToken.None))!.IsSameEdit(plain));

            // A new one round-trips both.
            TimelineMarker marker = new(Guid.NewGuid(), 4_000, "Intro ends");
            var kept = plain.WithSilenced(SequenceTrack.Text | SequenceTrack.Music).WithMarker(marker);
            await store.SaveAsync(sourceId, kept, CancellationToken.None);
            var loaded = await store.LoadAsync(sourceId, DURATION_MS, CancellationToken.None);
            Assert.NotNull(loaded);
            Assert.True(loaded.IsSameEdit(kept));
            Assert.Equal(SequenceTrack.Text | SequenceTrack.Music, loaded.Silenced);
            Assert.Equal([marker], loaded.Markers);

            // As an older NotPad reads it: the new members are ones it does not know, and are passed over.
            var json = await File.ReadAllTextAsync(path);
            Assert.Contains("\"Markers\"", json, StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, json.Replace("\"Markers\"", "\"FromALaterNotPad\"", StringComparison.Ordinal));
            var older = await store.LoadAsync(sourceId, DURATION_MS, CancellationToken.None);
            Assert.NotNull(older);
            Assert.Empty(older.Markers);
            Assert.True(older.WithMarker(marker).IsSameEdit(kept));

            // And a file kept before tracks could be hidden loads with every track playing.
            var lines = (await File.ReadAllLinesAsync(path)).Where(line => !line.Contains("\"Silenced\"", StringComparison.Ordinal)).ToList();
            await File.WriteAllLinesAsync(path, lines);
            var oldest = await store.LoadAsync(sourceId, DURATION_MS, CancellationToken.None);
            Assert.NotNull(oldest);
            Assert.Equal(SequenceTrack.None, oldest.Silenced);
            Assert.True(oldest.IsSameEdit(plain));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Preview_WithTextHidden_PaintsNoCaption_AsWithoutOne()
    {
        var edits = EditDecisionList.Whole(DURATION_MS).WithLooks(PictureLooks.None.WithCaption(_caption));
        var output = edits.WithSilenced(SequenceTrack.Text).ForOutput();

        using var shown = PictureLooksPainter.Apply(Grey(), new PictureMoment(edits.Looks, 1_500, 1, ApplyCrop: true));
        using var hidden = PictureLooksPainter.Apply(Grey(), new PictureMoment(output.Looks, 1_500, 1, ApplyCrop: true));
        using var plain = Grey();

        Assert.NotEqual(Pixels(plain), Pixels(shown));
        Assert.Equal(Pixels(plain), Pixels(hidden));
    }

    [Fact]
    public Task Save_WithTextHiddenAndMusicMuted_HasNeither_AsThePreviewShowsAndPlaysAsync() =>
        WithClipAsync(async (source, music, directory) =>
        {
            BackgroundMusic song = new(music, "music.wav", 2_000, Volume: 1, FadeInMs: 0, FadeOutMs: 0);
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000).WithLooks(PictureLooks.None.WithCaption(_caption)).WithMusic(song);

            var shown = await SaveAsync(source, edits, directory);
            var output = edits.WithSilenced(SequenceTrack.Text | SequenceTrack.Music).ForOutput();
            var silenced = await SaveAsync(source, output, directory);

            var band = (0, HEIGHT * 2 / 3, WIDTH, HEIGHT / 3);
            Assert.True(Count(await GrabAsync(shown, 1_500, directory), band, luma => luma > 220) > 40, "The caption is saved while shown.");
            Assert.Equal(0, Count(await GrabAsync(silenced, 1_500, directory), band, luma => luma > 220 || luma < 40));

            var heard = await AudioPeakReader.ReadAsync(TestFfmpeg.Path!, shown, CLIP_SECONDS * 1_000, NullLogSink.Instance, CancellationToken.None);
            Assert.True(heard.Peaks!.Between(200, 1_800).Maximum > 0.05f, "The music is saved while heard.");
            var muted = await AudioPeakReader.ReadAsync(TestFfmpeg.Path!, silenced, CLIP_SECONDS * 1_000, NullLogSink.Instance, CancellationToken.None);
            Assert.True(muted.Outcome != AudioPeaksOutcome.Read || muted.Peaks!.Between(200, 1_800).Maximum < 0.01f, "Muted music is still saved.");

            // Playback is built from the same output: no music to mix, no caption to paint.
            Assert.Null(output.Music);
            Assert.Empty(output.Looks.Captions);
        });

    /// <summary>A caption, a hidden area, music, a voice-over and a cut: something on every track.</summary>
    private static EditDecisionList Everything() =>
        EditDecisionList.Whole(DURATION_MS)
            .Cut(4_000, 5_000)
            .WithLooks(PictureLooks.None.WithCaption(_caption).WithHidden(_hidden))
            .WithMusic(_music)
            .WithVoice(_voice);

    private static DecodedImage Grey()
    {
        var stride = WIDTH * 4;
        var buffer = DecodedImage.RentBuffer(stride * HEIGHT);
        for (var at = 0; at < stride * HEIGHT; at += 4)
        {
            (buffer[at], buffer[at + 1], buffer[at + 2], buffer[at + 3]) = (BRIGHT / 2, BRIGHT / 2, BRIGHT / 2, 255);
        }

        return new DecodedImage(WIDTH, HEIGHT, stride, buffer, stride * HEIGHT);
    }

    private static byte[] Pixels(DecodedImage image) => image.Bgra[..(image.Stride * image.Height)];

    private static async Task<string> SaveAsync(string source, EditDecisionList edits, string directory)
    {
        var destination = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".mp4");
        Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);
        var result = await cutter.CutAsync(TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Balanced), destination, null, CancellationToken.None);
        Assert.True(result.Succeeded, result.Detail);
        return destination;
    }

    /// <summary>The frame at <paramref name="atMs"/> as one byte of brightness per pixel.</summary>
    private static async Task<byte[]> GrabAsync(string path, long atMs, string directory)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".gray");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-ss", FfmpegProcess.Seconds(atMs), "-i", path, "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        return await File.ReadAllBytesAsync(raw);
    }

    private static int Count(byte[] luma, (int X, int Y, int Width, int Height) box, Func<byte, bool> test)
    {
        var count = 0;
        for (var y = box.Y; y < box.Y + box.Height; y++)
        {
            for (var x = box.X; x < box.X + box.Width; x++)
            {
                if (test(luma[(y * WIDTH) + x]))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static async Task WithClipAsync(Func<string, string, string, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "rec.mp4");
            var picture = string.Create(CultureInfo.InvariantCulture, $"color=c=0x406890:size={WIDTH}x{HEIGHT}:rate=30");
            var made = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                FfmpegProcess.Quiet(
                    "-y", "-f", "lavfi", "-i", picture, "-t", CLIP_SECONDS.ToString(CultureInfo.InvariantCulture),
                    "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-movflags", "+faststart", "-f", "mp4", source),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(made.Succeeded, made.StderrTail);
            var music = Path.Combine(directory, "music.wav");
            var sung = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                FfmpegProcess.Quiet("-y", "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000", "-t", "2", music),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(sung.Succeeded, sung.StderrTail);
            await body(source, music, directory);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
