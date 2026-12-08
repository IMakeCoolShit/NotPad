using System.Globalization;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Microphone;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Recording a voice-over from the microphone in the editor: the countdown, the meter, Stop, the take added at the
/// playhead as one undoable change, a countdown called off, and no microphone said plainly.
/// </summary>
public sealed class RecordVoiceTests
{
    private const int CLIP_SECONDS = 6;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int TAKE_MS = 1_500;

    [Fact]
    public void Arguments_WriteTheTake_AndMeterItOnStdout()
    {
        var arguments = FfmpegMicrophone.Arguments(["-f", "pulse", "-i", "default"], "take.wav");

        Assert.Equal("take.wav", arguments[arguments.ToList().IndexOf("pcm_s16le") + 1]);
        Assert.Equal("pipe:1", arguments[^1]);
        Assert.Contains("s16le", arguments);
    }

    [Fact]
    public void PeakOf_IsTheLoudestSample()
    {
        byte[] samples = [0x00, 0x00, 0x00, 0x40, 0x00, 0xC0, 0x10, 0x00];

        Assert.Equal(0.5, FfmpegMicrophone.PeakOf(samples), 3);
        Assert.Equal(0, FfmpegMicrophone.PeakOf([]));
    }

    [Fact]
    public Task Record_CountsDown_Meters_AndAddsTheTakeAtThePlayheadAsync() => WithEditorAsync(async (editor, directory) =>
    {
        FakeMicrophone microphone = new(directory);
        editor.Microphone = microphone;
        editor.PositionMs = 1_000;

        Assert.True(editor.RecordVoiceCommand.CanExecute(null));
        editor.RecordVoiceCommand.Execute(null);
        Assert.True(editor.IsCountingDown);
        Assert.Equal(VideoEditorViewModel.COUNTDOWN_SECONDS, editor.CountdownNumber);
        Assert.Equal("Cancel", editor.RecordVoiceText);

        await HeadlessShell.SettleUntilAsync(() => editor.VoiceTake == VoiceTakeStage.Recording && editor.MicLevel > 0);
        Assert.Equal("Stop recording", editor.RecordVoiceText);
        Assert.Contains("speak now", editor.RecordVoiceHelpText, StringComparison.Ordinal);

        editor.RecordVoiceCommand.Execute(null);
        await editor.TakeTask!;

        Assert.Equal(VoiceTakeStage.Idle, editor.VoiceTake);
        Assert.True(microphone.Stopped);
        var voice = Assert.Single(editor.Edits!.Voices);
        Assert.Equal("Your voice 1", voice.Name);
        Assert.Equal(1_000, voice.AtResultMs);
        Assert.InRange(voice.LengthMs, TAKE_MS - 100, TAKE_MS + 100);
        Assert.True(File.Exists(voice.Path));
        Assert.Equal("Voice-over: Your voice 1", Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Voice).Title);

        editor.UndoCommand.Execute(null);
        Assert.Empty(editor.Edits.Voices);
    });

    [Fact]
    public Task Record_PressedAgainDuringTheCountdown_RecordsNothingAsync() => WithEditorAsync(async (editor, directory) =>
    {
        FakeMicrophone microphone = new(directory);
        editor.Microphone = microphone;

        editor.RecordVoiceCommand.Execute(null);
        editor.RecordVoiceCommand.Execute(null);
        await editor.TakeTask!;

        Assert.Equal(VoiceTakeStage.Idle, editor.VoiceTake);
        Assert.False(microphone.Started);
        Assert.Empty(editor.Edits!.Voices);
    });

    [Fact]
    public Task Record_WithNoMicrophone_SaysSoPlainlyAsync() => WithEditorAsync(async (editor, _) =>
    {
        editor.Microphone = new MissingMicrophone();

        editor.RecordVoiceCommand.Execute(null);
        await editor.TakeTask!;

        Assert.Equal(MicrophoneUnavailableException.NO_MICROPHONE_MESSAGE, editor.ErrorText);
        Assert.Equal(VoiceTakeStage.Idle, editor.VoiceTake);
        Assert.Empty(editor.Edits!.Voices);
    });

    private static Task WithEditorAsync(Func<VideoEditorViewModel, string, Task> body) =>
        HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                if (TestFfmpeg.Path == null)
                {
                    return;
                }

                var directory = TestFfmpeg.CreateScratchDirectory();
                try
                {
                    var noteId = await ActiveNoteAsync(viewModel);
                    var original = await AddMp4Async(services, noteId);
                    await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);
                    var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
                    await HeadlessShell.SettleUntilAsync(() => editor.SoundStatusText.Length > 0);
                    await body(editor, directory);
                    window.Close();
                }
                finally
                {
                    TestFfmpeg.DeleteScratchDirectory(directory);
                }
            });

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

    /// <summary>A microphone that "hears" a tone: the take is a real WAV made by ffmpeg, its meter half way up.</summary>
    private sealed class FakeMicrophone(string directory) : IMicrophone
    {
        public bool Started { get; private set; }

        public bool Stopped { get; private set; }

        public async Task<IMicrophoneTake> StartAsync(string wavPath, CancellationToken cancellationToken)
        {
            Started = true;
            Assert.False(wavPath.StartsWith(directory, StringComparison.OrdinalIgnoreCase));
            var run = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path!,
                FfmpegProcess.Quiet(
                    "-y", "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=48000", "-t", (TAKE_MS / 1_000d).ToString(CultureInfo.InvariantCulture), wavPath),
                TimeSpan.FromMinutes(1),
                null,
                cancellationToken);
            Assert.True(run.Succeeded, run.StderrTail);
            return new Take(this);
        }

        private sealed class Take(FakeMicrophone owner) : IMicrophoneTake
        {
            public double TakeLevel() => 0.5;

            public Task<long> StopAsync()
            {
                owner.Stopped = true;
                return Task.FromResult((long)TAKE_MS);
            }

            public void Dispose()
            {
            }
        }
    }

    private sealed class MissingMicrophone : IMicrophone
    {
        public Task<IMicrophoneTake> StartAsync(string wavPath, CancellationToken cancellationToken) =>
            throw new MicrophoneUnavailableException(MicrophoneUnavailableException.NO_MICROPHONE_MESSAGE);
    }
}
