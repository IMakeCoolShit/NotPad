using Avalonia.Headless;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Hotkeys;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Services;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The panel's record/stop flow while a stop is still saving.</summary>
/// <remarks>
/// The bug: the pill's Stop called the toggle, so a second click during the save found no live
/// session and started a recording nobody asked for. Now nothing starts while a save is pending,
/// the pill says Saving until the save ends, and an unreadable result is reported in words.
/// </remarks>
public sealed class AttachmentsPanelRecordingTests
{
    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task ClicksWhileSaving_NeverStartASecondRecordingAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                FakeRecordingSession session = new();
                FakeCaptureService capture = new(session);
                FakeShellHost host = new();
                StatusBarViewModel statusBar = new();
                CaptureOptionsViewModel captureOptions = new(capture, services.AppMeta, services.Dialogs, services.Log);
                using AttachmentsPanelViewModel panel = new(
                    services.Attachments,
                    capture,
                    services.Thumbnails,
                    services.Clipboard,
                    services.Shell,
                    services.FileStore,
                    services.Paths,
                    services.Mp4Exporter,
                    captureOptions,
                    statusBar,
                    services.Dialogs,
                    services.Log)
                {
                    Host = host,
                    NoteId = Guid.NewGuid()
                };

                await panel.ToggleRecordingCommand.ExecuteAsync(null);
                Assert.Equal(1, capture.Starts);
                var stopFromPill = Assert.IsType<Func<Task>>(host.StopCallback);

                var firstStop = stopFromPill();
                Assert.False(firstStop.IsCompleted);
                Assert.Equal(RecordingIndicatorMode.Saving, host.Events[^1].Mode);

                await stopFromPill();
                await panel.ToggleRecordingCommand.ExecuteAsync(null);
                Assert.Equal(1, capture.Starts);
                Assert.Equal(1, session.StopCalls);

                session.Finish(new RecordingResult(string.Empty, 0, 0, 0, 0, 0, false, RecordingOutcome.DiscardedUnreadable));
                await firstStop;
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1, capture.Starts);
                Assert.Equal(RecordingIndicatorMode.Saving, host.Events[^2].Mode);
                Assert.Null(host.Events[^1].Mode);
                Assert.Contains("could not be saved", statusBar.WarningText, StringComparison.Ordinal);
                Assert.False(panel.IsRecording);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task NotPadWindowOnly_NeitherHidesTheShellNorAsksForARegionAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                FakeRecordingSession session = new();
                FakeCaptureService capture = new(session);
                FakeWindowCapture windowCapture = new();
                FakeShellHost host = new() { AppWindowCapture = windowCapture };
                using var panel = CreatePanel(services, capture, host);
                await panel.CaptureOptions.ToggleAppWindowOnlyCommand.ExecuteAsync(null);

                await panel.ToggleRecordingCommand.ExecuteAsync(null);

                Assert.True(panel.IsRecording);
                Assert.Equal(0, capture.Starts);
                Assert.Same(windowCapture, Assert.Single(capture.AppWindowStarts));
                Assert.Equal(0, host.Prepares);

                var stop = panel.ToggleRecordingCommand.ExecuteAsync(null);
                session.Finish(new RecordingResult(string.Empty, 0, 0, 0, 0, 0, false, RecordingOutcome.DiscardedEmpty));
                await stop;

                // Nothing was hidden, so nothing is restored.
                Assert.Equal(0, host.Finishes);
                Assert.False(panel.IsRecording);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task NotPadWindowOnly_WithNoWindow_SaysSoAndRecordsNothingAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                FakeCaptureService capture = new(new FakeRecordingSession());
                FakeShellHost host = new() { IsStatusVisibleToUser = true };
                using var panel = CreatePanel(services, capture, host);
                await panel.CaptureOptions.ToggleAppWindowOnlyCommand.ExecuteAsync(null);

                await panel.ToggleRecordingCommand.ExecuteAsync(null);

                Assert.False(panel.IsRecording);
                Assert.Empty(capture.AppWindowStarts);
                Assert.Equal(0, capture.Starts);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task HiddenShell_StaysHiddenUntilTheRecordingStopsAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                FakeRecordingSession session = new();
                FakeCaptureService capture = new(session);
                FakeShellHost host = new();
                using var panel = CreatePanel(services, capture, host);

                await panel.ToggleRecordingCommand.ExecuteAsync(null);
                Assert.True(panel.IsRecording);
                Assert.Equal(0, host.Finishes);

                var stop = panel.ToggleRecordingCommand.ExecuteAsync(null);
                Assert.Equal(0, host.Finishes);

                session.Finish(new RecordingResult(string.Empty, 0, 0, 0, 0, 0, false, RecordingOutcome.DiscardedEmpty));
                await stop;
                Assert.Equal(1, host.Finishes);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task FailedStart_GivesTheShellBackAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                FakeCaptureService capture = new(new FakeRecordingSession()) { StartFailure = new InvalidOperationException("no ffmpeg") };
                FakeShellHost host = new();
                using var panel = CreatePanel(services, capture, host);

                await panel.ToggleRecordingCommand.ExecuteAsync(null);

                Assert.False(panel.IsRecording);
                Assert.Equal(1, host.Finishes);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task ScreenshotDuringARecording_NeverTakesOverTheWindowsRestoreAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                FakeRecordingSession session = new();
                TaskCompletionSource<RegionSelection> region = new();
                FakeCaptureService capture = new(session);
                FakeShellHost host = new() { NextSelection = region.Task };
                using var panel = CreatePanel(services, capture, host);

                // Mid-setup: the recording has hidden the window and is waiting on the region.
                var start = panel.ToggleRecordingCommand.ExecuteAsync(null);
                await panel.TakeScreenshotCommand.ExecuteAsync(null);
                Assert.Equal(1, host.Prepares);
                Assert.Equal(0, host.Finishes);

                region.SetResult(RegionSelection.WholeScreen);
                await start;
                Assert.True(panel.IsRecording);

                // Live: the window is the recording's to restore.
                await panel.TakeScreenshotCommand.ExecuteAsync(null);
                Assert.Equal(1, host.Prepares);
                Assert.Equal(0, host.Finishes);

                var stop = panel.ToggleRecordingCommand.ExecuteAsync(null);
                session.Finish(new RecordingResult(string.Empty, 0, 0, 0, 0, 0, false, RecordingOutcome.DiscardedEmpty));
                await stop;
                Assert.Equal(1, host.Finishes);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task ScreenshotDuringARecording_WindowBackInView_HidesItForTheShotAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                FakeRecordingSession session = new();
                FakeCaptureService capture = new(session);
                FakeShellHost host = new();
                using var panel = CreatePanel(services, capture, host);

                await panel.ToggleRecordingCommand.ExecuteAsync(null);
                Assert.True(panel.IsRecording);

                // The user brought the window back mid-recording: it would be in the screenshot.
                host.IsWindowInTheShot = true;
                await panel.TakeScreenshotCommand.ExecuteAsync(null);
                Assert.Equal(2, host.Prepares);
                Assert.Equal(1, host.Finishes);

                var stop = panel.ToggleRecordingCommand.ExecuteAsync(null);
                session.Finish(new RecordingResult(string.Empty, 0, 0, 0, 0, 0, false, RecordingOutcome.DiscardedEmpty));
                await stop;
                return true;
            },
            CancellationToken.None);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Screenshot_IsCopiedAsAPicture_WithoutAskingAsync(bool shellInView) =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync("shot", cancellationToken: CancellationToken.None);

                ScriptedDialogs dialogs = new();
                FakeClipboard clipboard = new();
                FakeCaptureService capture = new(new FakeRecordingSession());
                FakeShellHost host = new() { IsStatusVisibleToUser = shellInView };
                StatusBarViewModel statusBar = new();
                using var panel = CreatePanel(services, capture, host, clipboard, statusBar, dialogs);
                panel.NoteId = note.Id;

                await panel.TakeScreenshotCommand.ExecuteAsync(null);

                Assert.Empty(dialogs.Confirms);
                Assert.Empty(dialogs.Errors);
                Assert.Equal(AttachmentsPanelPasteTests.MakePng(), Assert.Single(clipboard.Images));
                Assert.Empty(clipboard.Files);
                Assert.StartsWith("Screenshot attached (1x1) and copied to the clipboard.", statusBar.WarningText, StringComparison.Ordinal);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task ScreenshotChord_GoesThroughTheSameCopyAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync("shot", cancellationToken: CancellationToken.None);

                FakeClipboard clipboard = new();
                FakeCaptureService capture = new(new FakeRecordingSession());
                using var panel = CreatePanel(services, capture, new FakeShellHost(), clipboard);
                panel.NoteId = note.Id;
                var chords = App.BuildHotkeyCommands(true, panel.TakeScreenshotCommand, panel.ToggleRecordingCommand, panel.TakeScreenshotCommand);

                chords[GlobalHotkey.Screenshot].Execute(null);
                await HeadlessShell.SettleUntilAsync(() => clipboard.Images.Count > 0);

                Assert.Single(clipboard.Images);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task Screenshot_WithCopyingTurnedOff_LeavesTheClipboardAloneAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync("shot", cancellationToken: CancellationToken.None);

                FakeClipboard clipboard = new();
                StatusBarViewModel statusBar = new();
                using var panel = CreatePanel(
                    services, new FakeCaptureService(new FakeRecordingSession()), new FakeShellHost(), clipboard, statusBar);
                panel.NoteId = note.Id;
                await panel.CaptureOptions.ToggleCopyToClipboardCommand.ExecuteAsync(null);
                Assert.False(panel.CaptureOptions.CopyCapturesToClipboard);

                await panel.TakeScreenshotCommand.ExecuteAsync(null);
                await panel.CopyMarkedUpImageAsync(new Attachment { Id = Guid.NewGuid() }, AttachmentsPanelPasteTests.MakePng());

                Assert.Empty(clipboard.Images);
                Assert.Empty(clipboard.Files);
                Assert.StartsWith("Screenshot attached (1x1). Click", statusBar.WarningText, StringComparison.Ordinal);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task Screenshot_WhenTheClipboardThrows_IsStillAttachedAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync("shot", cancellationToken: CancellationToken.None);

                ScriptedDialogs dialogs = new();
                FakeClipboard clipboard = new() { Failure = new InvalidOperationException("clipboard busy") };
                StatusBarViewModel statusBar = new();
                using var panel = CreatePanel(
                    services, new FakeCaptureService(new FakeRecordingSession()), new FakeShellHost(), clipboard, statusBar, dialogs);
                panel.NoteId = note.Id;

                await panel.TakeScreenshotCommand.ExecuteAsync(null);

                Assert.Empty(dialogs.Errors);
                Assert.Single(await services.Attachments.ListAsync(note.Id, CancellationToken.None));
                Assert.StartsWith("Screenshot attached (1x1). Click", statusBar.WarningText, StringComparison.Ordinal);
                return true;
            },
            CancellationToken.None);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Recording_IsCopiedAsAFileUnderItsNameAsync(bool notPadWindowOnly) =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync("clips", cancellationToken: CancellationToken.None);

                FakeRecordingSession session = new();
                FakeCaptureService capture = new(session);
                FakeShellHost host = new() { AppWindowCapture = new FakeWindowCapture() };
                FakeClipboard clipboard = new();
                StatusBarViewModel statusBar = new();
                using var panel = CreatePanel(services, capture, host, clipboard, statusBar);
                panel.NoteId = note.Id;
                if (notPadWindowOnly)
                {
                    await panel.CaptureOptions.ToggleAppWindowOnlyCommand.ExecuteAsync(null);
                }

                await panel.ToggleRecordingCommand.ExecuteAsync(null);
                Assert.Equal(notPadWindowOnly ? 1 : 0, capture.AppWindowStarts.Count);

                // An MP4 straight from the session needs no export, so the test does not depend on ffmpeg.
                var fileName = Guid.NewGuid().ToString("N") + AppConstants.MP4_EXTENSION;
                byte[] video = [1, 2, 3, 4];
                await services.FileStore.WriteAsync(fileName, video, CancellationToken.None);
                var stop = panel.ToggleRecordingCommand.ExecuteAsync(null);
                session.Finish(new RecordingResult(fileName, video.Length, 640, 480, 2, 1000, false, RecordingOutcome.Committed));
                await stop;

                var copied = Assert.Single(Assert.Single(clipboard.Files));
                Assert.EndsWith(AppConstants.MP4_EXTENSION, copied, StringComparison.OrdinalIgnoreCase);
                Assert.StartsWith("Recording", Path.GetFileName(copied), StringComparison.Ordinal);
                Assert.Equal(video, await File.ReadAllBytesAsync(copied));
                Assert.Empty(clipboard.Images);
                Assert.EndsWith("Copied to the clipboard.", statusBar.WarningText, StringComparison.Ordinal);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task MarkedUpPicture_ReplacesTheCaptureOnTheClipboardAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);

                FakeClipboard clipboard = new();
                StatusBarViewModel statusBar = new();
                using var panel = CreatePanel(
                    services, new FakeCaptureService(new FakeRecordingSession()), new FakeShellHost(), clipboard, statusBar);
                byte[] marked = [9, 8, 7];

                await panel.CopyMarkedUpImageAsync(new Attachment { Id = Guid.NewGuid() }, marked);

                Assert.Equal(marked, Assert.Single(clipboard.Images));
                Assert.Contains("copied to the clipboard", statusBar.WarningText, StringComparison.Ordinal);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task EditVideo_OnARecordingTile_AsksTheShellToOpenTheEditorAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync("clips", cancellationToken: CancellationToken.None);
                var source = Path.Combine(environment.RootDirectory, "clip" + AppConstants.RECORDING_EXTENSION);
                WriteRecording(services, source);
                var recording = await services.Attachments.ImportFileAsync(note.Id, source, CancellationToken.None);

                FakeShellHost host = new();
                using var panel = CreatePanel(services, new FakeCaptureService(new FakeRecordingSession()), host);
                panel.NoteId = note.Id;
                await panel.LoadAsync(note.Id);
                var tile = Assert.Single(panel.Items);
                Assert.True(tile.CanEditVideo);

                await tile.EditVideoCommand.ExecuteAsync(null);

                var opened = Assert.Single(host.EditorsOpened);
                Assert.Equal(recording.Id, opened.Source.Id);
                Assert.Equal(note.Id, opened.NoteId);
                Assert.Equal([recording.DisplayName], opened.Names);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task EditVideo_OnAnImageTile_IsNotOfferedAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var note = await services.Notes.CreateAsync("shots", cancellationToken: CancellationToken.None);
                await services.Attachments.AddImageAsync(note.Id, "shot", AttachmentsPanelPasteTests.MakePng(), CancellationToken.None);

                FakeShellHost host = new();
                using var panel = CreatePanel(services, new FakeCaptureService(new FakeRecordingSession()), host);
                panel.NoteId = note.Id;
                await panel.LoadAsync(note.Id);
                var tile = Assert.Single(panel.Items);

                Assert.False(tile.CanEditVideo);
                await tile.EditVideoCommand.ExecuteAsync(null);
                Assert.Empty(host.EditorsOpened);
                return true;
            },
            CancellationToken.None);

    private static void WriteRecording(AppServices services, string path)
    {
        const int edge = 16;
        var frame = services.Codec.EncodeJpeg(new byte[edge * edge * 4], edge, edge, edge * 4, 80, 0);
        using var stream = File.Create(path);
        using var writer = RecordingWriter.Create(stream, edge, edge, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true);
        writer.WriteFrame(0, frame);
        writer.WriteFrame(500, frame);
        writer.Complete(1000);
    }

    private static AttachmentsPanelViewModel CreatePanel(
        AppServices services,
        FakeCaptureService capture,
        FakeShellHost host,
        IClipboardService? clipboard = null,
        StatusBarViewModel? statusBar = null,
        IDialogService? dialogs = null) =>
        new(
            services.Attachments,
            capture,
            services.Thumbnails,
            clipboard ?? services.Clipboard,
            services.Shell,
            services.FileStore,
            services.Paths,
            services.Mp4Exporter,
            new CaptureOptionsViewModel(capture, services.AppMeta, dialogs ?? services.Dialogs, services.Log),
            statusBar ?? new StatusBarViewModel(),
            dialogs ?? services.Dialogs,
            services.Log)
        {
            Host = host,
            NoteId = Guid.NewGuid()
        };

    /// <summary>Records what a capture put on the clipboard; throws from every write when <see cref="Failure"/> is set.</summary>
    private sealed class FakeClipboard : IClipboardService
    {
        public Exception? Failure { get; init; }

        public List<byte[]> Images { get; } = [];

        public List<IReadOnlyList<string>> Files { get; } = [];

        public bool IsAvailable => true;

        public Task<byte[]?> TryGetImagePngAsync() => Task.FromResult<byte[]?>(null);

        public Task<IReadOnlyList<string>> TryGetFilePathsAsync() => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> TryGetTextAsync() => Task.FromResult<string?>(null);

        public Task SetTextAsync(string text) => Task.CompletedTask;

        public Task<bool> SetImageAsync(ReadOnlyMemory<byte> png)
        {
            if (Failure != null)
            {
                return Task.FromException<bool>(Failure);
            }

            Images.Add(png.ToArray());
            return Task.FromResult(true);
        }

        public Task<bool> SetFilesAsync(IReadOnlyList<string> paths)
        {
            if (Failure != null)
            {
                return Task.FromException<bool>(Failure);
            }

            Files.Add([.. paths]);
            return Task.FromResult(true);
        }
    }

    private sealed class FakeCaptureService(IRecordingSession session) : ICaptureService
    {
        public int Starts { get; private set; }

        /// <summary>Thrown by the next start, as a missing or crashing ffmpeg would.</summary>
        public Exception? StartFailure { get; init; }

        public Task<CaptureSupport> GetSupportAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new CaptureSupport(true, null, false));

        public Task<IReadOnlyList<CaptureDisplay>> GetDisplaysAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CaptureDisplay>>([]);

        public Task<ScreenshotResult> CaptureScreenshotAsync(CaptureRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ScreenshotResult(AttachmentsPanelPasteTests.MakePng(), 1, 1));

        public Task WarmUpRecordingAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IRecordingSession> StartRecordingAsync(
            Guid noteId, RecordingOptions options, CaptureRequest request, CancellationToken cancellationToken = default)
        {
            Starts++;
            return StartFailure == null ? Task.FromResult(session) : Task.FromException<IRecordingSession>(StartFailure);
        }

        /// <summary>The window backend each "NotPad window only" start was given.</summary>
        public List<IScreenCaptureFactory> AppWindowStarts { get; } = [];

        public Task<IRecordingSession> StartAppWindowRecordingAsync(
            Guid noteId,
            RecordingOptions options,
            int delaySeconds,
            IScreenCaptureFactory windowCapture,
            CancellationToken cancellationToken = default)
        {
            AppWindowStarts.Add(windowCapture);
            return Task.FromResult(session);
        }
    }

    private sealed class FakeRecordingSession : IRecordingSession
    {
        private readonly TaskCompletionSource<RecordingResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<string>? Failed
        {
            add { }
            remove { }
        }

        public int StopCalls { get; private set; }

        public bool IsRunning => !_result.Task.IsCompleted;

        public int Width => 640;

        public int Height => 480;

        public RecordingStats ReadStats() => RecordingStats.Empty;

        public Task<RecordingResult> StopAsync()
        {
            StopCalls++;
            return _result.Task;
        }

        public Task AbortAsync() => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void Finish(RecordingResult result) => _result.SetResult(result);
    }

    /// <summary>Records what the pill was told; a null mode is a hide.</summary>
    private sealed class FakeShellHost : IShellHost
    {
        public List<(RecordingIndicatorMode? Mode, string Text)> Events { get; } = [];

        public Func<Task>? StopCallback { get; private set; }

        public bool IsStatusVisibleToUser { get; set; }

        public bool IsWindowInTheShot { get; set; }

        public Task FlushPendingEditsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task OpenNoteForCaptureAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public int Prepares { get; private set; }

        public int Finishes { get; private set; }

        public Task PrepareForCaptureAsync(bool hideWindow)
        {
            Prepares++;
            return Task.CompletedTask;
        }

        public void FinishCapture() => Finishes++;

        /// <summary>What the next region pick resolves to; the whole screen at once unless a test holds it open.</summary>
        public Task<RegionSelection>? NextSelection { get; set; }

        public Task<RegionSelection> SelectCaptureRegionAsync()
        {
            var selection = NextSelection ?? Task.FromResult(RegionSelection.WholeScreen);
            NextSelection = null;
            return selection;
        }

        public void ShowRecordingIndicator(Func<Task> stopAsync) => StopCallback = stopAsync;

        public void UpdateRecordingIndicator(RecordingIndicatorState state) => Events.Add((state.Mode, state.ElapsedText));

        public void HideRecordingIndicator() => Events.Add((null, string.Empty));

        public Task OpenViewerAsync(
            IReadOnlyList<Attachment> attachments, Guid selectedId, bool startAnnotating = false, long? startPositionMs = null) =>
            Task.CompletedTask;

        public Task NotifyAttachmentsChangedAsync(Guid noteId) => Task.CompletedTask;

        /// <summary>Each attachment the editor was opened on, with the names it was told are taken.</summary>
        public List<(Attachment Source, Guid NoteId, IReadOnlyCollection<string> Names)> EditorsOpened { get; } = [];

        public Task OpenVideoEditorAsync(
            Attachment source, Guid noteId, Func<Attachment, Task> onSaved, Func<IReadOnlyCollection<string>> existingNames)
        {
            EditorsOpened.Add((source, noteId, existingNames()));
            return Task.CompletedTask;
        }

        public Task NotifyAttachmentRemovedAsync(Guid attachmentId) => Task.CompletedTask;

        /// <summary>What <see cref="CreateAppWindowCapture"/> hands out; null means there is no window.</summary>
        public IScreenCaptureFactory? AppWindowCapture { get; set; }

        public IScreenCaptureFactory? CreateAppWindowCapture() => AppWindowCapture;
    }

    /// <summary>Stands in for the window backend; the panel only passes it on.</summary>
    private sealed class FakeWindowCapture : IScreenCaptureFactory
    {
        public IScreenCapture Create(CaptureIntent intent = CaptureIntent.Screenshot) => new UnsupportedScreenCapture("fake");
    }
}
