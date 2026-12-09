using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels;
using NotPad.Views;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Music under a video: looped or cut to the result, at its volume and through its fades, ducked under the recording's
/// own sound, saved by ffmpeg, and added, listed, undone and saved through the real editor window.
/// </summary>
public sealed class BackgroundMusicTests
{
    private const int CLIP_SECONDS = 3;
    private const int MUSIC_MS = 1_200;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;

    [Fact]
    public void Music_LoopsAndFades_InResultTime()
    {
        BackgroundMusic music = new("song.mp3", "song.mp3", 2_000, Volume: 0.5, FadeInMs: 1_000, FadeOutMs: 1_000);

        Assert.Equal(500, music.MusicMsAt(2_500));
        Assert.True(music.LoopsFor(5_000));
        Assert.False(music.LoopsFor(2_000));
        Assert.Equal(0, music.GainAt(0, 10_000));
        Assert.Equal(0.25, music.GainAt(500, 10_000), 3);
        Assert.Equal(0.5, music.GainAt(5_000, 10_000), 3);
        Assert.Equal(0.25, music.GainAt(9_500, 10_000), 3);

        // Fades are cut short so both fit a short result.
        Assert.Equal(400, music.FadeInLengthMs(800));
    }

    [Fact]
    public void Edit_KeepsItsMusicThroughOtherChanges_AndCanLoseIt()
    {
        BackgroundMusic music = new("song.mp3", "song.mp3", 2_000);
        var edits = EditDecisionList.Whole(10_000).WithMusic(music);

        Assert.True(edits.HasChanges);
        var cut = edits.Cut(1_000, 2_000).Split(5_000).Mute(6_000, 7_000);
        Assert.Same(music, cut.Music);
        Assert.False(edits.IsSameEdit(EditDecisionList.Whole(10_000)));
        Assert.Null(cut.WithMusic(null).Music);
        Assert.False(EditDecisionList.Whole(10_000).WithMusic(music).WithMusic(null).HasChanges);
    }

    [Fact]
    public void SaveArguments_LoopTheMusic_AndMixItUnderTheSound()
    {
        BackgroundMusic music = new("song.mp3", "song.mp3", 2_000);
        var edits = EditDecisionList.Whole(10_000).Cut(1_000, 2_000).WithMusic(music);

        var withSound = Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: true, "libx264", "out.mp4");
        var graph = withSound[withSound.ToList().IndexOf("-filter_complex") + 1];
        Assert.Contains("-stream_loop", withSound);
        Assert.Contains("song.mp3", withSound);
        Assert.Contains("[1:a]atrim=end=" + FfmpegProcess.Seconds(9_000), graph, StringComparison.Ordinal);
        Assert.Contains("sidechaincompress", graph, StringComparison.Ordinal);
        Assert.Contains("amix=inputs=2:duration=first", graph, StringComparison.Ordinal);

        // A silent recording gets the music as its only sound.
        var silent = Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: false, "libx264", "out.mp4");
        Assert.Contains("[a]", silent);
        Assert.Contains("-c:a", silent);
        Assert.DoesNotContain("-an", silent);

        // "Without sound" means without the music too.
        var mute = Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: true, "libx264", "out.mp4", new VideoSaveOptions(SaveQuality.Balanced) { WithoutSound = true });
        Assert.DoesNotContain("song.mp3", mute);

        // Not ducked: mixed as it is.
        var plain = Mp4Cutter.BuildArguments("in.mp4", edits.WithMusic(music with { LowerUnderSpeech = false }), hasAudio: true, "libx264", "out.mp4");
        Assert.DoesNotContain(plain, argument => argument.Contains("sidechaincompress", StringComparison.Ordinal));
    }

    [Fact]
    public void Ducking_GlidesDownUnderSound_AndBackUpAfter()
    {
        var duck = 1d;
        for (var chunk = 0; chunk < 10; chunk++)
        {
            duck = MusicMixer.NextDuck(duck, 0.5f, 20, lowerUnderSpeech: true);
        }

        Assert.Equal(BackgroundMusic.DUCKED_LEVEL, duck, 3);
        duck = MusicMixer.NextDuck(duck, 0, 60, lowerUnderSpeech: true);
        Assert.InRange(duck, BackgroundMusic.DUCKED_LEVEL + 0.01, 0.99);
        Assert.Equal(1, MusicMixer.NextDuck(0.3, 0.5f, 20, lowerUnderSpeech: false));
        Assert.Equal(0, MusicMixer.GainAt(new PlaybackMusic(new BackgroundMusic("a", "a", 1_000, FadeOutMs: 0), 0, 500), 600));
    }

    [Fact]
    public void Probe_ReadsTheLengthFromTheListing()
    {
        Assert.Equal(83_450, Mp4Probe.ParseDuration("  Duration: 00:01:23.45, start: 0.000000, bitrate: 128 kb/s"));
        Assert.Null(Mp4Probe.ParseDuration("Duration: N/A, bitrate: N/A"));
    }

    [Fact]
    public Task Save_SilentClipWithShortMusic_HasTheMusicLoopedToItsEndAsync() =>
        WithFilesAsync(withAudio: false, async (clip, music, directory) =>
        {
            BackgroundMusic song = new(music, "music.wav", MUSIC_MS, Volume: 1, FadeInMs: 0, FadeOutMs: 0);
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000).WithMusic(song);
            var saved = Path.Combine(directory, "saved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

            var result = await cutter.CutAsync(TestFfmpeg.Path!, clip, edits, new VideoSaveOptions(SaveQuality.Balanced), saved, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            var peaks = await AudioPeakReader.ReadAsync(TestFfmpeg.Path!, saved, CLIP_SECONDS * 1_000, NullLogSink.Instance, CancellationToken.None);
            Assert.Equal(AudioPeaksOutcome.Read, peaks.Outcome);

            // The music is 1.2 s long; past it, it has looped round and still plays.
            Assert.True(peaks.Peaks!.Between(2_400, 2_800).Maximum > 0.05f);
        });

    [Fact]
    public Task Save_ClipWithSound_DuckedMusic_KeepsTheEditsLengthAsync() =>
        WithFilesAsync(withAudio: true, async (clip, music, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000).Cut(500, 1_000).WithMusic(new BackgroundMusic(music, "music.wav", MUSIC_MS));
            var saved = Path.Combine(directory, "saved.mp4");
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

            var result = await cutter.CutAsync(TestFfmpeg.Path!, clip, edits, new VideoSaveOptions(SaveQuality.Best), saved, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            Assert.InRange(result.DurationMs, edits.ResultDurationMs - 150, edits.ResultDurationMs + 150);
        });

    [Fact]
    public Task Save_MusicFileGone_SaysSoAsync() =>
        WithFilesAsync(withAudio: false, async (clip, music, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000).WithMusic(new BackgroundMusic(Path.Combine(directory, "gone.mp3"), "gone.mp3", MUSIC_MS));
            Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

            var result = await cutter.CutAsync(TestFfmpeg.Path!, clip, edits, VideoSaveOptions.Default, Path.Combine(directory, "x.mp4"), null, CancellationToken.None);

            Assert.False(result.Succeeded);
            Assert.Contains("gone.mp3", result.Detail, StringComparison.Ordinal);
        });

    [Fact]
    public Task Editor_AddMusic_IsListed_DrawnOnItsLane_Undoable_AndSavedAsync()
    {
        ScriptedDialogs dialogs = new();
        return HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                if (TestFfmpeg.Path == null)
                {
                    return;
                }

                var directory = TestFfmpeg.CreateScratchDirectory();
                try
                {
                    var music = await MakeMusicAsync(directory);
                    dialogs.OpenFilesAnswer = [music];
                    var noteId = await ActiveNoteAsync(viewModel);
                    var original = await AddMp4Async(services, noteId);
                    await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);
                    var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
                    await HeadlessShell.SettleUntilAsync(() => editor.SoundStatusText.Length > 0);

                    Assert.False(editor.HasMusic);
                    Assert.True(editor.AddMusicCommand.CanExecute(null));
                    await editor.AddMusicCommand.ExecuteAsync(null);

                    Assert.True(editor.HasMusic);
                    Assert.Equal("music.wav", editor.MusicName);
                    Assert.Contains("played 3 times", editor.MusicSummaryText, StringComparison.Ordinal);
                    var change = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Music);
                    Assert.Equal("Music: music.wav", change.Title);

                    editor.MusicVolumePercent = 80;
                    editor.MusicLowersUnderSpeech = false;
                    Assert.Equal(0.8, editor.Edits!.Music!.Volume, 3);
                    Assert.False(editor.Edits.Music.LowerUnderSpeech);

                    // Its own lane, with its waveform once read.
                    await HeadlessShell.SettleUntilAsync(() => editor.MusicPeaks != null);
                    var lane = window.FindControl<TrackTimeline>("Timeline")!;
                    using (window.CaptureRenderedFrame())
                    {
                        Assert.NotEmpty(editor.Timeline.TrackOf(SequenceTrackKind.Music).Clips);
                        Assert.True(lane.DrawnWaveColumns(SequenceTrackKind.Music) > 0);
                    }

                    editor.UndoCommand.Execute(null);
                    editor.UndoCommand.Execute(null);
                    editor.UndoCommand.Execute(null);
                    Assert.False(editor.HasMusic);
                    editor.RedoCommand.Execute(null);
                    Assert.True(editor.HasMusic);

                    editor.RemoveChangeCommand.Execute(Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Music));
                    Assert.False(editor.HasMusic);
                    editor.UndoCommand.Execute(null);

                    editor.SaveCommand.Execute(null);
                    await HeadlessShell.SettleUntilAsync(() => editor.HasExported && viewModel.Attachments.Items.Count == 2);
                    var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
                    var peaks = await AudioPeakReader.ReadAsync(
                        TestFfmpeg.Path, services.FileStore.GetFullPath(saved.FileName), CLIP_SECONDS * 1_000, NullLogSink.Instance, CancellationToken.None);
                    Assert.Equal(AudioPeaksOutcome.Read, peaks.Outcome);
                    Assert.True(peaks.Peaks!.Loudest > 0.05f);
                }
                finally
                {
                    TestFfmpeg.DeleteScratchDirectory(directory);
                }
            },
            dialogs);
    }

    [Fact]
    public Task Editor_AddVoiceOver_StartsAtThePlayhead_IsListed_AndUndoableAsync()
    {
        ScriptedDialogs dialogs = new();
        return HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                if (TestFfmpeg.Path == null)
                {
                    return;
                }

                var directory = TestFfmpeg.CreateScratchDirectory();
                try
                {
                    dialogs.OpenFilesAnswer = [await MakeMusicAsync(directory)];
                    var noteId = await ActiveNoteAsync(viewModel);
                    var original = await AddMp4Async(services, noteId);
                    await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);
                    var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
                    await HeadlessShell.SettleUntilAsync(() => editor.SoundStatusText.Length > 0);

                    Assert.False(editor.HasVoices);
                    editor.PositionMs = 1_000;
                    await editor.AddVoiceCommand.ExecuteAsync(null);

                    var voice = Assert.Single(editor.Edits!.Voices);
                    Assert.Equal(1_000, voice.AtResultMs);
                    Assert.True(editor.HasVoices);
                    var change = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Voice);
                    Assert.Equal("Voice-over: music.wav", change.Title);

                    editor.VoiceVolumePercent = 150;
                    Assert.Equal(1.5, Assert.Single(editor.Edits.Voices).Volume, 3);

                    // On its own lane: moved, trimmed and made quieter there, each one undo step, the trim listed.
                    using (window.CaptureRenderedFrame())
                    {
                        Assert.NotEmpty(editor.Timeline.TrackOf(SequenceTrackKind.Voice).Clips);
                    }

                    Assert.Contains(editor.SnapTargets, target => target == 1_000);
                    Assert.True(editor.MoveVoice(voice.Id, 1_500));
                    Assert.True(editor.TrimVoice(voice.Id, 1_700, 2_500));
                    Assert.True(editor.SetVoiceVolume(voice.Id, 0.5));
                    var shaped = Assert.Single(editor.Edits.Voices);
                    Assert.Equal((1_700L, 200L, 800L, 0.5), (shaped.AtResultMs, shaped.FromMs, shaped.LengthMs, shaped.Volume));
                    Assert.Contains("trimmed", Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Voice).Detail, StringComparison.Ordinal);
                    Assert.Contains(editor.SnapTargets, target => target == 2_500);
                    editor.UndoCommand.Execute(null);
                    editor.UndoCommand.Execute(null);
                    Assert.Equal(1_500, Assert.Single(editor.Edits.Voices).AtResultMs);
                    editor.UndoCommand.Execute(null);
                    Assert.Equal(1_000, Assert.Single(editor.Edits.Voices).AtResultMs);

                    editor.RemoveChangeCommand.Execute(Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Voice));
                    Assert.False(editor.HasVoices);
                    editor.UndoCommand.Execute(null);
                    Assert.True(editor.HasVoices);
                    window.Close();
                }
                finally
                {
                    TestFfmpeg.DeleteScratchDirectory(directory);
                }
            },
            dialogs);
    }

    private static async Task<string> MakeMusicAsync(string directory)
    {
        var music = Path.Combine(directory, "music.wav");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet(
                "-y", "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=48000", "-t", (MUSIC_MS / 1_000d).ToString(CultureInfo.InvariantCulture), music),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        return music;
    }

    private static async Task WithFilesAsync(bool withAudio, Func<string, string, string, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var clip = Path.Combine(directory, "clip.mp4");
            await TestFfmpeg.MakeClipAsync(clip, CLIP_SECONDS, WIDTH, HEIGHT, 30, withAudio, fragmented: false, CancellationToken.None);
            await body(clip, await MakeMusicAsync(directory), directory);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    private static async Task<Attachment> AddMp4Async(AppServices services, Guid noteId)
    {
        var storedName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.MP4_EXTENSION);
        await TestFfmpeg.MakeClipAsync(services.FileStore.GetFullPath(storedName), CLIP_SECONDS, WIDTH, HEIGHT, 30, withAudio: false, fragmented: false, CancellationToken.None);
        return await services.Attachments.AddRecordingAsync(
            noteId,
            "demo.mp4",
            new RecordingResult(storedName, services.FileStore.GetSize(storedName), WIDTH, HEIGHT, 0, CLIP_SECONDS * 1_000, false, RecordingOutcome.Committed));
    }

    private static async Task<(VideoEditorWindow Window, VideoEditorViewModel Editor)> OpenFromTileAsync(MainWindowViewModel viewModel, Guid attachmentId)
    {
        VideoEditorWindow? opened = null;
        void Capture(VideoEditorWindow window, RoutedEventArgs _) => opened = window;
        using var subscription = Window.WindowOpenedEvent.AddClassHandler<VideoEditorWindow>(Capture);

        var tile = Assert.Single(viewModel.Attachments.Items, item => item.Id == attachmentId);
        tile.EditVideoCommand.Execute(null);
        await HeadlessShell.SettleUntilAsync(() => opened?.DataContext is VideoEditorViewModel { DurationMs: > 0, IsLoading: false });
        Dispatcher.UIThread.RunJobs();
        return (opened!, (VideoEditorViewModel)opened!.DataContext!);
    }

    private static async Task<Guid> ActiveNoteAsync(MainWindowViewModel viewModel)
    {
        if (viewModel.Attachments.NoteId is { } noteId)
        {
            return noteId;
        }

        IShellHost host = viewModel;
        await host.OpenNoteForCaptureAsync(CancellationToken.None);
        return viewModel.Attachments.NoteId ?? throw new InvalidOperationException("No note to attach to.");
    }
}
