using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Hotkeys;
using NotPad.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>Every chord press leaves a log line saying what became of it.</summary>
/// <remarks>
/// "I pressed the record chord and nothing happened" has three causes — the command ran, it was
/// refused, or the press outlived shutdown — and the log must tell them apart.
/// </remarks>
public sealed class GlobalHotkeyServiceTests
{
    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task Presses_LogWhetherTheCommandRanOrWasRefusedAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                FakeBackend backend = new();
                RecordingLog log = new();
                using GlobalHotkeyService service = new(new FakeBackendFactory(backend), log);
                Window window = new();
                FakeCommand screenshot = new(canExecute: true);
                FakeCommand recording = new(canExecute: false);
                service.Attach(
                    window,
                    new Dictionary<GlobalHotkey, ICommand>
                    {
                        [GlobalHotkey.Screenshot] = screenshot,
                        [GlobalHotkey.ToggleRecording] = recording,
                        [GlobalHotkey.QuickCapture] = new FakeCommand(canExecute: true)
                    },
                    _ => { });

                backend.Press(GlobalHotkey.Screenshot);
                backend.Press(GlobalHotkey.ToggleRecording);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(1, screenshot.Executions);
                Assert.Equal(0, recording.Executions);
                Assert.Contains(log.Lines, line => line.Contains("ran its command. Hotkey=Screenshot", StringComparison.Ordinal));
                Assert.Contains(log.Lines, line => line.Contains("refused", StringComparison.Ordinal) && line.Contains("ToggleRecording", StringComparison.Ordinal));
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task PressPendingAtShutdown_IsIgnoredAndLoggedAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                FakeBackend backend = new();
                RecordingLog log = new();
                GlobalHotkeyService service = new(new FakeBackendFactory(backend), log);
                FakeCommand screenshot = new(canExecute: true);
                service.Attach(new Window(), new Dictionary<GlobalHotkey, ICommand> { [GlobalHotkey.Screenshot] = screenshot }, _ => { });

                backend.Press(GlobalHotkey.Screenshot);
                service.Dispose();
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(0, screenshot.Executions);
                Assert.Contains(log.Lines, line => line.Contains("after shutdown", StringComparison.Ordinal));
                Assert.True(backend.Disposed);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task Attach_OnlyGivenHotkeys_AreRegisteredAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                FakeBackend backend = new();
                using GlobalHotkeyService service = new(new FakeBackendFactory(backend), new RecordingLog());
                List<string> warnings = [];
                Window window = new();
                service.Attach(window, new Dictionary<GlobalHotkey, ICommand> { [GlobalHotkey.QuickCapture] = new FakeCommand(true) }, warnings.Add);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // Whether the headless window has a native handle is the platform's business; either way
                // only the given chord may be taken, or named in the warning.
                if (backend.Registered != null)
                {
                    Assert.Equal([GlobalHotkey.QuickCapture], backend.Registered);
                }
                else
                {
                    var warning = Assert.Single(warnings);
                    Assert.Contains(AppConstants.SHORTCUT_QUICK_CAPTURE, warning, StringComparison.Ordinal);
                    Assert.DoesNotContain(AppConstants.SHORTCUT_SCREENSHOT, warning, StringComparison.Ordinal);
                }

                window.Close();
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task Invoke_HotkeyWithoutCommand_IsLoggedAndIgnoredAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                FakeBackend backend = new();
                RecordingLog log = new();
                using GlobalHotkeyService service = new(new FakeBackendFactory(backend), log);
                FakeCommand quickCapture = new(canExecute: true);
                service.Attach(new Window(), new Dictionary<GlobalHotkey, ICommand> { [GlobalHotkey.QuickCapture] = quickCapture }, _ => { });

                backend.Press(GlobalHotkey.Screenshot);
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(0, quickCapture.Executions);
                Assert.Contains(log.Lines, line => line.Contains("no command behind it. Hotkey=Screenshot", StringComparison.Ordinal));
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task Attach_Unsupported_SetsProblemAndRaisesStatusChangedAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                const string reason = "No shortcuts here.";
                using GlobalHotkeyService service = new(new FakeBackendFactory(new FakeBackend(reason)), new RecordingLog());
                var changes = 0;
                service.StatusChanged += (_, _) => changes++;
                List<string> warnings = [];

                service.Attach(new Window(), new Dictionary<GlobalHotkey, ICommand> { [GlobalHotkey.QuickCapture] = new FakeCommand(true) }, warnings.Add);

                Assert.False(service.IsQuickCaptureActive);
                Assert.Equal(reason, service.Problem);
                Assert.Equal(1, changes);
                Assert.Equal([reason], warnings);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task ClosingCancelled_KeepsTheChordsAsync() =>
        _session.Value.Dispatch(
            () =>
            {
                FakeBackend backend = new();
                using GlobalHotkeyService service = new(new FakeBackendFactory(backend), new RecordingLog());
                FakeCommand quickCapture = new(canExecute: true);
                Window window = new();
                window.Closing += (_, e) => e.Cancel = true;
                service.Attach(window, new Dictionary<GlobalHotkey, ICommand> { [GlobalHotkey.QuickCapture] = quickCapture }, _ => { });
                window.Show();
                Dispatcher.UIThread.RunJobs();

                // The shell hides to the tray by cancelling the close; the chord must still work afterwards.
                window.Close();
                Dispatcher.UIThread.RunJobs();
                backend.Press(GlobalHotkey.QuickCapture);
                Dispatcher.UIThread.RunJobs();

                Assert.True(window.IsVisible);
                Assert.False(backend.Disposed);
                Assert.Equal(1, quickCapture.Executions);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public void BuildHotkeyCommands_CaptureUnsupported_KeepsQuickCaptureOnly()
    {
        FakeCommand quickCapture = new(true);

        var commands = App.BuildHotkeyCommands(
            captureSupported: false, new FakeCommand(true), new FakeCommand(true), quickCapture);

        var only = Assert.Single(commands);
        Assert.Equal(GlobalHotkey.QuickCapture, only.Key);
        Assert.Same(quickCapture, only.Value);
    }

    [Fact]
    public void BuildHotkeyCommands_CaptureSupported_TakesAllThreeChords()
    {
        var commands = App.BuildHotkeyCommands(
            captureSupported: true, new FakeCommand(true), new FakeCommand(true), new FakeCommand(true));

        Assert.Equal(
            [GlobalHotkey.Screenshot, GlobalHotkey.ToggleRecording, GlobalHotkey.QuickCapture],
            commands.Keys.Order());
    }

    private sealed class FakeBackendFactory(IGlobalHotkeyBackend backend) : IGlobalHotkeyBackendFactory
    {
        public IGlobalHotkeyBackend Create() => backend;
    }

    private sealed class FakeBackend(string? unsupportedReason = null) : IGlobalHotkeyBackend
    {
        public event EventHandler<GlobalHotkey>? Pressed;

        public bool IsSupported => unsupportedReason == null;

        public string? UnsupportedReason => unsupportedReason;

        public bool Disposed { get; private set; }

        public IReadOnlyCollection<GlobalHotkey>? Registered { get; private set; }

        public GlobalHotkeyRegistration Register(nint windowHandle, IReadOnlyCollection<GlobalHotkey> hotkeys)
        {
            Registered = hotkeys;
            return GlobalHotkeyRegistration.Complete;
        }

        public bool TryHandleNativeMessage(uint message, nint wParam) => false;

        public void Press(GlobalHotkey hotkey) => Pressed?.Invoke(this, hotkey);

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeCommand(bool canExecute) : ICommand
    {
        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public int Executions { get; private set; }

        public bool CanExecute(object? parameter) => canExecute;

        public void Execute(object? parameter) => Executions++;
    }

    private sealed class RecordingLog : ILogSink
    {
        public List<string> Lines { get; } = [];

        public void Info(string message) => Lines.Add(message);

        public void Warn(string message) => Lines.Add(message);

        public void Error(string message, Exception? exception = null) => Lines.Add(message);
    }
}
