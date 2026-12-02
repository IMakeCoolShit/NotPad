using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Hotkeys;

namespace NotPad.Services;

/// <summary>Wires a platform hotkey backend to the shell window and to one command per chord.</summary>
/// <remarks>
/// <para>
/// <b>This is the only type in the feature that touches Avalonia.</b> Everything under
/// <c>Core/Hotkeys/</c> speaks in <c>nint</c>, <c>uint</c> and <c>string</c>, which is what keeps
/// <c>CoreLayerPurityTests</c> green (ADR-08) and what lets the mask expansion, the repeat gate and
/// the Wayland decision be tested on the Windows build machine.
/// </para>
/// <para>
/// <b>The command is invoked exactly the way the key binding invokes it</b> — <c>CanExecute</c>
/// then <c>Execute</c>, never <c>ExecuteAsync</c>. <c>AsyncRelayCommand</c> refuses a second press
/// through <c>CanExecute</c> and <c>ExecuteAsync</c> does not consult it, so calling the latter
/// would let a background press start a second recording over a live session and strand its capture
/// thread, its staging handle and its pooled buffers until the process exits.
/// </para>
/// <para>
/// <b>Nothing here throws.</b> A failed registration is a value, reported through
/// <c>reportWarning</c>; the alternative is an exception on the startup path, which turns a
/// convenience feature into an application that will not start.
/// </para>
/// <para>
/// <b>Closing the window does not release the chords.</b> The shell may hide to the tray instead of closing,
/// and <c>Window.Closing</c> fires before a handler can cancel the close, so releasing there gave the chords away
/// on every cancelled close and left a tray-resident application whose hotkey silently did nothing. Release now
/// happens explicitly when shutdown starts (the shell calls <see cref="Dispose"/>), with <c>Window.Closed</c> as the
/// backstop.
/// </para>
/// <para>
/// <b>The outcome is a state, not only a message.</b> <see cref="IsQuickCaptureActive"/> and <see cref="Problem"/>
/// let Settings and the status bar show whether the quick-note chord works, so a failed registration is visible
/// after the one-off warning has gone.
/// </para>
/// <para>
/// <b>No <c>IGlobalHotkeyService</c> interface.</b> Nothing substitutes this, so
/// it does not get one. The substitutable seam is <c>IGlobalHotkeyBackend</c>, which has three
/// implementations and is where the tests live.
/// </para>
/// </remarks>
internal sealed class GlobalHotkeyService(IGlobalHotkeyBackendFactory backends, ILogSink log) : IDisposable
{
    private readonly GlobalHotkeyGate _gate = new();

    private Win32Properties.CustomWndProcHookCallback? _hookCallback;
    private IGlobalHotkeyBackend? _backend;
    private Window? _window;
    private IReadOnlyDictionary<GlobalHotkey, ICommand> _commands = new Dictionary<GlobalHotkey, ICommand>();
    private Action<string>? _reportWarning;
    private bool _disposed;

    /// <summary>True when the chords are registered, possibly with a limitation that <see cref="Problem"/> describes.</summary>
    public bool IsQuickCaptureActive { get; private set; }

    /// <summary>Why the chords are missing or limited; null when every chord registered cleanly or none was tried yet.</summary>
    public string? Problem { get; private set; }

    /// <summary>Raised on the UI thread whenever <see cref="IsQuickCaptureActive"/> or <see cref="Problem"/> changes.</summary>
    public event EventHandler? StatusChanged;

    /// <summary>Takes the chords that have a command, and starts routing them. Never throws.</summary>
    /// <remarks>
    /// Called once, from <c>App.StartAsync</c>, on the UI thread. When the window has no native
    /// handle yet the work is deferred to <c>Window.Opened</c>, so the ordering between the
    /// framework showing the window and the asynchronous startup finishing does not matter.
    /// </remarks>
    /// <param name="window">The shell window. Its handle is the registration target on Windows.</param>
    /// <param name="commands">
    /// One command per chord to take — the same objects the in-window key bindings use. Only these
    /// chords are registered, so a chord with no command is never taken from other applications.
    /// </param>
    /// <param name="reportWarning">
    /// Where a refusal or a limitation is shown. The caller passes
    /// <c>StatusBarViewModel.ShowStickyMessage</c>; a callback rather than the ViewModel itself
    /// keeps <c>Services</c> from depending on <c>ViewModels</c>, the same way
    /// <c>DialogService</c> takes a <c>Func&lt;Window?&gt;</c> rather than the window.
    /// </param>
    public void Attach(
        Window window,
        IReadOnlyDictionary<GlobalHotkey, ICommand> commands,
        Action<string> reportWarning)
    {
        if (_disposed || _backend != null)
        {
            log.Warn("GlobalHotkeyService - Attach ignored because this service is already attached or disposed.");
            return;
        }

        _window = window;
        _commands = commands;
        _reportWarning = reportWarning;

        _backend = backends.Create();
        _backend.Pressed += OnHotkeyPressed;

        if (!_backend.IsSupported)
        {
            var reason = _backend.UnsupportedReason ?? "System-wide shortcuts are not available in this session.";

            log.Info($"GlobalHotkeyService - No system-wide shortcuts. Reason={reason}");
            SetStatus(isActive: false, reason);
            reportWarning(reason);
            return;
        }

        // Not Closing: the shell may cancel a close and hide to the tray, and the chords must survive that. The
        // shell releases them when shutdown starts, before the flush, so a press during the several hundred
        // milliseconds of flushing cannot start a capture on an application that is going away; Closed is the
        // backstop for a window that closes without that path.
        window.Closed += OnWindowClosed;

        if (window.TryGetPlatformHandle() is { Handle: not 0 } handle)
        {
            RegisterWith(handle.Handle);
            return;
        }

        // Startup is asynchronous and the window is shown first, so this is normally already
        // available - but the ordering is not guaranteed and a null handle is not an error.
        window.Opened += OnWindowOpened;
    }

    /// <summary>Releases the chords and stops the listener. Idempotent: called when shutdown starts, on <c>Window.Closed</c>, and from <c>AppServices</c>.</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        var window = _window;
        if (window != null)
        {
            window.Opened -= OnWindowOpened;
            window.Closed -= OnWindowClosed;

            if (_hookCallback != null && OperatingSystem.IsWindows())
            {
                Win32Properties.RemoveWndProcHookCallback(window, _hookCallback);
            }
        }

        _hookCallback = null;

        var backend = _backend;
        if (backend != null)
        {
            backend.Pressed -= OnHotkeyPressed;
            backend.Dispose();
        }

        _backend = null;
        _window = null;
        _commands = new Dictionary<GlobalHotkey, ICommand>();
        _reportWarning = null;
    }

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        var window = _window;
        if (window == null)
        {
            return;
        }

        window.Opened -= OnWindowOpened;

        if (window.TryGetPlatformHandle() is { Handle: not 0 } handle)
        {
            RegisterWith(handle.Handle);
            return;
        }

        // An opened window with no native handle is a platform this feature cannot reach at all,
        // and saying so beats a listener that silently never hears anything.
        log.Warn("GlobalHotkeyService - The shell window has no native handle, so no system-wide shortcuts were taken.");
        var message = $"System-wide shortcuts could not be set up in this session. {DescribeChords()} still work "
            + $"while {AppConstants.APP_NAME} has focus.";
        SetStatus(isActive: false, message);
        _reportWarning?.Invoke(message);
    }

    private void OnWindowClosed(object? sender, EventArgs e) => Dispose();

    /// <summary>Hooks the window procedure where the platform needs it, then takes the chords.</summary>
    /// <remarks>
    /// The hook is added before the registration rather than after, so a <c>WM_HOTKEY</c> cannot
    /// arrive between the two and be dropped. The delegate is held in a field because
    /// <c>RemoveWndProcHookCallback</c> matches on delegate identity, and a fresh one built at
    /// removal time would leave the original installed against a window that is closing.
    /// </remarks>
    private void RegisterWith(nint windowHandle)
    {
        var backend = _backend;
        var window = _window;

        if (_disposed || backend == null || window == null)
        {
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            // Guarded rather than relying on the non-Windows no-op, so the intent is visible and
            // nothing depends on an implementation detail of the toolkit.
            _hookCallback = OnWindowMessage;
            Win32Properties.AddWndProcHookCallback(window, _hookCallback);
        }

        var registration = backend.Register(windowHandle, [.. _commands.Keys]);

        if (registration.Reason == null)
        {
            log.Info($"GlobalHotkeyService - System-wide shortcuts registered. Chords={string.Join(",", _commands.Keys.Select(GlobalHotkeyChords.Describe))}");
            SetStatus(isActive: true, problem: null);
            return;
        }

        log.Warn($"GlobalHotkeyService - Registered={registration.IsRegistered} Reason={registration.Reason}");
        SetStatus(registration.IsRegistered, registration.Reason);
        _reportWarning?.Invoke(registration.Reason);
    }

    /// <summary>The whole of the Windows message path: one comparison, delegated to the backend.</summary>
    private nint OnWindowMessage(nint hWnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if (_backend != null && _backend.TryHandleNativeMessage(message, wParam))
        {
            handled = true;
        }

        return 0;
    }

    /// <summary>Turns a press on any thread into one command invocation on the UI thread.</summary>
    /// <remarks>
    /// <b>It posts even on Windows, where it is already on the UI thread</b>, for two reasons: one
    /// rule instead of a platform-dependent one, and a window procedure is not a place to start a
    /// ten-minute recording — the post lets <c>AppWndProc</c> return first.
    /// </remarks>
    private void OnHotkeyPressed(object? sender, GlobalHotkey hotkey)
    {
        if (_disposed)
        {
            return;
        }

        if (!_gate.TryAccept(hotkey, Environment.TickCount64))
        {
            log.Warn($"GlobalHotkeyService - Swallowed a repeat of a chord already acted on. Hotkey={hotkey}");
            return;
        }

        // One line per press, deliberately. The whole feature happens while the user is looking at
        // another application, so "did the chord reach us at all" is the first question anyone
        // debugging it asks, and without this the log cannot tell a chord that never arrived from
        // one that arrived and was refused.
        log.Info($"GlobalHotkeyService - Chord pressed. Hotkey={hotkey}");

        Dispatcher.UIThread.Post(() => Invoke(hotkey));
    }

    private void Invoke(GlobalHotkey hotkey)
    {
        if (_disposed)
        {
            // The post outlived the shutdown that released the chords. Starting a capture on an
            // application that is already flushing its buffers is the one outcome worth refusing.
            log.Warn($"GlobalHotkeyService - A hotkey arrived after shutdown and was ignored. Hotkey={hotkey}");
            return;
        }

        if (!_commands.TryGetValue(hotkey, out var command))
        {
            log.Warn($"GlobalHotkeyService - A hotkey fired with no command behind it. Hotkey={hotkey}");
            return;
        }

        if (!command.CanExecute(null))
        {
            // A capture or a recording start is already in flight, or there is no note open. Not
            // silent: a background press that does nothing is indistinguishable from a broken
            // feature, and this is the line that tells them apart.
            log.Warn($"GlobalHotkeyService - A hotkey was refused because its command cannot run now. Hotkey={hotkey}");
            return;
        }

        command.Execute(null);
        log.Info($"GlobalHotkeyService - Hotkey ran its command. Hotkey={hotkey}");
    }

    private void SetStatus(bool isActive, string? problem)
    {
        if (IsQuickCaptureActive == isActive && string.Equals(Problem, problem, StringComparison.Ordinal))
        {
            return;
        }

        IsQuickCaptureActive = isActive;
        Problem = problem;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private string DescribeChords() => string.Join(", ", _commands.Keys.Select(GlobalHotkeyChords.Describe));
}
