using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Hotkeys.Linux;

/// <summary>Takes the requested chords with a passive <c>XGrabKey</c> on the root window.</summary>
/// <remarks>
/// It opens its own X connection: the grab uses <c>owner_events: false</c>, so the chord reaches only this
/// connection (never Avalonia's), and sharing one connection across two threads is not allowed without
/// <c>XInitThreads</c>. The display is opened and grabbed on the calling thread so <see cref="Register"/> can
/// report a refusal synchronously, then handed to the event thread, which alone touches it afterwards
/// (including ungrab and close). The loop polls every 50 ms instead of blocking on the socket, to avoid a
/// libc <c>poll</c> import and a second wake-up connection.
/// </remarks>
[SupportedOSPlatform("linux")]
internal sealed class X11GlobalHotkeys : IGlobalHotkeyBackend
{
    /// <summary>Milliseconds the event thread sleeps when the X queue is empty.</summary>
    private const int POLL_INTERVAL_MS = 50;

    /// <summary>Milliseconds <see cref="Dispose"/> waits for the event thread before giving up.</summary>
    private const int STOP_TIMEOUT_MS = 2000;

    private const string THREAD_NAME = "NotPad X11 hotkeys";

    private readonly ILogSink _log;
    private readonly ManualResetEventSlim _wake = new(false);
    private readonly Thread _thread;
    private readonly Dictionary<uint, GlobalHotkey> _hotkeysByKeycode = [];
    private readonly HashSet<GlobalHotkey> _heldDown = [];

    private nint _display;
    private nuint _rootWindow;
    private uint[] _modifierMasks = [];
    private bool _detectableAutoRepeat;
    private bool _listening;
    private bool _disposed;
    private volatile bool _stopping;

    public X11GlobalHotkeys(ILogSink log)
    {
        _log = log;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = THREAD_NAME
        };
    }

    public bool IsSupported => true;

    public string? UnsupportedReason => null;

    public event EventHandler<GlobalHotkey>? Pressed;

    public GlobalHotkeyRegistration Register(nint windowHandle, IReadOnlyCollection<GlobalHotkey> hotkeys)
    {
        // Before the first grab, not after it. A BadAccess from a chord another application already
        // owns is the ordinary outcome of a collision, and under Xlib's default handler it calls
        // exit() and takes every unsaved note with it.
        Capture.Linux.X11ErrorTrap.EnsureInstalled();

        try
        {
            _display = NativeMethodsX11.XOpenDisplay(null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new GlobalHotkeyRegistration(
                false,
                "The X11 client library (libX11.so.6) is not installed, so there are no system-wide shortcuts. "
                + $"{AppConstants.SHORTCUT_SCREENSHOT} and {AppConstants.SHORTCUT_TOGGLE_RECORDING} still work while "
                + $"{AppConstants.APP_NAME} has focus. ({ex.GetType().Name})");
        }

        if (_display == 0)
        {
            return new GlobalHotkeyRegistration(
                false,
                "Could not open the X11 display for the system-wide shortcuts, so "
                + $"{AppConstants.SHORTCUT_SCREENSHOT} and {AppConstants.SHORTCUT_TOGGLE_RECORDING} only work while "
                + $"{AppConstants.APP_NAME} has focus.");
        }

        // Per-client, so Avalonia's connection is unaffected. The return value is checked first: without
        // XKB it is False and `supported` was never written. A refusal is absorbed by GlobalHotkeyGate.
        _detectableAutoRepeat = NativeMethodsX11.XkbSetDetectableAutoRepeat(_display, true, out var supported) != 0
            && supported != 0;

        _rootWindow = NativeMethodsX11.XDefaultRootWindow(_display);
        _modifierMasks = X11HotkeyChords.Expand(X11HotkeyChords.BASE_MODIFIER_MASK);

        var missing = ResolveKeycodes(hotkeys);
        if (missing != null)
        {
            CloseDisplay();
            return new GlobalHotkeyRegistration(false, missing);
        }

        var refusal = LinuxHotkeySupport.DescribeRefusedGrabs(GrabEach());
        if (refusal != null && _hotkeysByKeycode.Count == 0)
        {
            CloseDisplay();
            return new GlobalHotkeyRegistration(false, refusal);
        }

        _listening = true;
        _thread.Start();

        var waylandDisplay = Environment.GetEnvironmentVariable(Capture.Linux.NativeMethodsX11.WAYLAND_DISPLAY_ENVIRONMENT_VARIABLE);
        var x11Display = Environment.GetEnvironmentVariable(Capture.Linux.NativeMethodsX11.DISPLAY_ENVIRONMENT_VARIABLE);

        // Some chords refused still leaves the ones that were taken working, which the user should be told.
        string?[] reasons = [refusal, LinuxHotkeySupport.DescribeLimitation(x11Display, waylandDisplay)];
        var reason = string.Join(" ", reasons.OfType<string>());
        return new GlobalHotkeyRegistration(true, reason.Length == 0 ? null : reason);
    }

    /// <summary>Always false. X11 has no window messages; the grab has its own connection.</summary>
    public bool TryHandleNativeMessage(uint message, nint wParam) => false;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _stopping = true;
        _wake.Set();

        if (_listening && !_thread.Join(STOP_TIMEOUT_MS))
        {
            // Survivable rather than fatal: the thread is a background thread, so it cannot hold
            // the process open, and the X server drops the grabs when the connection dies with it.
            // The wake handle is deliberately left undisposed, because the thread is still inside
            // Wait on it and disposing it would turn a slow shutdown into a logged exception.
            _log.Warn($"X11GlobalHotkeys - The hotkey listener did not stop within {STOP_TIMEOUT_MS} ms. The process still exits.");
            return;
        }

        if (!_listening)
        {
            // Register either never ran or failed, in which case it already closed what it opened.
            CloseDisplay();
        }

        _wake.Dispose();
    }

    /// <summary>Looks up this keyboard's keycode for each chord, or says which one it has no key for.</summary>
    /// <remarks>
    /// A keysym is layout-independent; a keycode is not, so it has to be asked for rather than
    /// assumed. Zero means no key on this keyboard produces that symbol at all, which is a refusal
    /// the user can act on rather than a grab that silently never fires.
    /// </remarks>
    private string? ResolveKeycodes(IReadOnlyCollection<GlobalHotkey> hotkeys)
    {
        foreach (var hotkey in hotkeys)
        {
            var keycode = NativeMethodsX11.XKeysymToKeycode(_display, X11HotkeyChords.KeysymFor(hotkey));

            if (keycode == 0)
            {
                // No "it still works while the window has focus": a layout with no key for that
                // symbol has none for the window binding either. The menu is the honest advice.
                return $"This keyboard layout has no key for {GlobalHotkeyChords.Describe(hotkey)}, so "
                    + $"{GlobalHotkeyChords.DescribeAction(hotkey)} has no shortcut at all. Use the Capture menu.";
            }

            _hotkeysByKeycode[keycode] = hotkey;
        }

        return null;
    }

    /// <summary>Grabs each chord against every lock-modifier combination, and returns the chords that were refused.</summary>
    /// <remarks>
    /// <c>XGrabKey</c> reports a refusal only asynchronously as <c>BadAccess</c>, so the absorbed-error counter is
    /// read before each chord's grabs and again after its <c>XSync</c>: one chord owned elsewhere then costs only
    /// that chord. A refused chord's partial grabs are let go and it is dropped. The counter is process-wide, but
    /// this runs once at startup with the UI thread (Avalonia's X client) blocked here; a false positive only costs
    /// that chord.
    /// </remarks>
    private List<GlobalHotkey> GrabEach()
    {
        List<GlobalHotkey> refused = [];

        foreach (var (keycode, hotkey) in _hotkeysByKeycode.ToList())
        {
            var errorsBefore = Capture.Linux.X11ErrorTrap.SuppressedErrorCount;

            foreach (var mask in _modifierMasks)
            {
                NativeMethodsX11.XGrabKey(
                    _display,
                    (int)keycode,
                    mask,
                    _rootWindow,
                    ownerEvents: false,
                    NativeMethodsX11.GRAB_MODE_ASYNC,
                    NativeMethodsX11.GRAB_MODE_ASYNC);
            }

            NativeMethodsX11.XSync(_display, discard: false);

            var absorbed = Capture.Linux.X11ErrorTrap.SuppressedErrorCount - errorsBefore;
            if (absorbed == 0)
            {
                continue;
            }

            _log.Warn($"X11GlobalHotkeys - A key grab was refused. Hotkey={hotkey} AbsorbedErrors={absorbed}");
            Ungrab(keycode);
            NativeMethodsX11.XSync(_display, discard: false);
            _hotkeysByKeycode.Remove(keycode);
            refused.Add(hotkey);
        }

        return refused;
    }

    private void Run()
    {
        try
        {
            while (!_stopping)
            {
                if (NativeMethodsX11.XPending(_display) == 0)
                {
                    _wake.Wait(POLL_INTERVAL_MS);
                    continue;
                }

                XEventBuffer buffer = default;

                // Cannot block: XPending has already said the queue is non-empty, and this is the
                // only thread reading this connection.
                NativeMethodsX11.XNextEvent(_display, ref buffer);
                HandleEvent(ref buffer);
            }
        }
        catch (Exception exception)
        {
            // A legitimate last-resort boundary: this is a background thread,
            // so an escaping exception is an unobserved failure that kills the listener with nothing
            // written anywhere. The grabs are still released by the finally below.
            _log.Error(
                "X11GlobalHotkeys - The hotkey listener stopped. The system-wide shortcuts will not fire again this "
                + "session; the in-window shortcuts still work.",
                exception);
        }
        finally
        {
            ReleaseGrabs();
            CloseDisplay();
        }
    }

    /// <summary>Turns one X event into at most one <see cref="Pressed"/>.</summary>
    /// <remarks>
    /// A passive key grab only delivers <c>KeyPress</c>/<c>KeyRelease</c>, so the buffer is reinterpreted as
    /// <see cref="XKeyEvent"/>. The down flag turns auto-repeat (repeat presses with no release) into one press;
    /// where detectable auto-repeat is unavailable, <c>GlobalHotkeyGate</c> absorbs the repeats.
    /// </remarks>
    private void HandleEvent(ref XEventBuffer buffer)
    {
        ref var keyEvent = ref Unsafe.As<XEventBuffer, XKeyEvent>(ref buffer);

        if (!_hotkeysByKeycode.TryGetValue(keyEvent.keycode, out var hotkey))
        {
            return;
        }

        if (keyEvent.type == NativeMethodsX11.KEY_RELEASE)
        {
            _heldDown.Remove(hotkey);
            return;
        }

        if (keyEvent.type != NativeMethodsX11.KEY_PRESS)
        {
            return;
        }

        var wasAlreadyDown = !_heldDown.Add(hotkey);

        if (wasAlreadyDown && _detectableAutoRepeat)
        {
            return;
        }

        Pressed?.Invoke(this, hotkey);
    }

    private void ReleaseGrabs()
    {
        if (_display == 0)
        {
            return;
        }

        foreach (var keycode in _hotkeysByKeycode.Keys)
        {
            Ungrab(keycode);
        }

        NativeMethodsX11.XSync(_display, discard: false);
    }

    /// <summary>Lets go of one keycode under every lock-modifier combination. Only this client's grabs are affected.</summary>
    private void Ungrab(uint keycode)
    {
        foreach (var mask in _modifierMasks)
        {
            NativeMethodsX11.XUngrabKey(_display, (int)keycode, mask, _rootWindow);
        }
    }

    private void CloseDisplay()
    {
        if (_display == 0)
        {
            return;
        }

        NativeMethodsX11.XCloseDisplay(_display);
        _display = 0;
    }
}
