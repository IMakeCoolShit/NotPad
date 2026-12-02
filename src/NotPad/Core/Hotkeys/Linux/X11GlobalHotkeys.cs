using System.Runtime.CompilerServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Hotkeys.Linux;

/// <summary>Takes the requested chords with a passive <c>XGrabKey</c> on the root window.</summary>
/// <remarks>
/// <para>
/// <b>It has its own X connection, and that is the whole design.</b> The grab is made with
/// <c>owner_events: false</c>, which makes the server report the <c>KeyPress</c> to the grabbing
/// client on the grabbing connection and to nobody else — including Avalonia, whose connection
/// therefore never sees the chord even when this application's own window has focus. One shared
/// connection would mean the toolkit and this listener pulling events off the same queue from two
/// threads, which Xlib without <c>XInitThreads</c> does not allow.
/// </para>
/// <para>
/// <b>The display is opened and grabbed on the calling thread, then handed to the event thread and
/// never touched from anywhere else again</b> — including the ungrab and the close, which run at
/// the end of the loop. Xlib forbids <i>concurrent</i> use of one <c>Display*</c>, not a sequential
/// handoff across a <c>Thread.Start</c>, which carries a full memory barrier. The rejected
/// alternative — opening and grabbing on the event thread — makes <see cref="Register"/> either
/// asynchronous, so a refusal has nowhere to be reported from, or a bounded wait on the UI thread
/// with a timeout that then needs its own reason string.
/// </para>
/// <para>
/// <b>The loop polls every 50 ms rather than blocking on the connection's file descriptor.</b> A
/// press therefore waits at most 50 ms, averaging 25, before it is noticed — invisible next to the
/// capture itself and next to the 0/3/5-second delay the Capture menu offers. The alternatives were
/// weighed: <c>poll(2)</c> on <c>XConnectionNumber</c> is genuinely event-driven but adds this
/// project's first <c>libc.so.6</c> import, which breaks on musl and would need a second, untested
/// code path; a wake-up window plus <c>XSendEvent</c> from a second connection adds four more X
/// calls and a shutdown path that hangs if the second <c>XOpenDisplay</c> fails; wrapping a
/// <c>Socket</c> around the X file descriptor is a clever trick over a Unix domain socket, which is
/// exactly what the house style says not to reach for.
/// </para>
/// <para>
/// An explicit constructor rather than a primary one, because it wires a thread and a
/// <c>ManualResetEventSlim</c>, which is real construction work.
/// </para>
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

        // Per-client, so this changes nothing about how Avalonia sees the keyboard on its own
        // connection. Both the return value and the out parameter are checked: the return is False
        // on a server with no XKB at all, and in that case Xlib has no reason to have written to
        // `supported`, so reading it alone would be reading whatever was on the stack. A server
        // that refuses this is the case GlobalHotkeyGate exists to absorb.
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

        if (!TryGrab())
        {
            ReleaseGrabs();
            CloseDisplay();

            // Not "they still work while NotPad has focus": an XGrabKey held by another
            // client sends the key press to that client and to nobody else, exactly as
            // RegisterHotKey does on Windows, so the in-window binding does not fire either.
            return new GlobalHotkeyRegistration(
                false,
                $"Another application already owns one of {string.Join(", ", hotkeys.Select(GlobalHotkeyChords.Describe))}. "
                + $"While it does, those key combinations do not reach {AppConstants.APP_NAME} at all — use the menus, "
                + "or close the other application.");
        }

        _listening = true;
        _thread.Start();

        var waylandDisplay = Environment.GetEnvironmentVariable(Capture.Linux.NativeMethodsX11.WAYLAND_DISPLAY_ENVIRONMENT_VARIABLE);
        var x11Display = Environment.GetEnvironmentVariable(Capture.Linux.NativeMethodsX11.DISPLAY_ENVIRONMENT_VARIABLE);

        return new GlobalHotkeyRegistration(true, LinuxHotkeySupport.DescribeLimitation(x11Display, waylandDisplay));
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

    /// <summary>Grabs every chord against every lock-modifier combination, and says whether it worked.</summary>
    /// <remarks>
    /// <para>
    /// <b>The absorbed-error counter is the only signal a passive grab offers.</b> <c>XGrabKey</c>
    /// has no return value and reports its refusal asynchronously as a <c>BadAccess</c>, so the
    /// counter is read, every grab is issued, <c>XSync</c> waits for the server to have processed
    /// all of them, and the counter is read again.
    /// </para>
    /// <para>
    /// <b>This is a heuristic, because the counter is process-wide.</b> It is sound at the one
    /// moment it is used: the only other X client in this process is Avalonia's, whose event loop
    /// runs on the UI thread — the very thread blocked inside this method — and a recording cannot
    /// be running, because this is called once, at startup. It is also asymmetric in the safe
    /// direction: a false positive costs the system-wide shortcuts and leaves the in-window ones,
    /// while trusting a refused grab would leave a chord that silently never fires.
    /// </para>
    /// </remarks>
    private bool TryGrab()
    {
        var errorsBefore = Capture.Linux.X11ErrorTrap.SuppressedErrorCount;

        foreach (var keycode in _hotkeysByKeycode.Keys)
        {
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
        }

        NativeMethodsX11.XSync(_display, discard: false);

        var absorbed = Capture.Linux.X11ErrorTrap.SuppressedErrorCount - errorsBefore;
        if (absorbed == 0)
        {
            return true;
        }

        _log.Warn($"X11GlobalHotkeys - At least one key grab was refused. AbsorbedErrors={absorbed}");
        return false;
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
    /// <para>
    /// The buffer is reinterpreted rather than copied field by field: every <c>XEvent</c> member
    /// begins with the same <c>type</c>, <c>serial</c>, <c>send_event</c>, <c>display</c>,
    /// <c>window</c> prefix, and a passive key grab only ever delivers <c>KeyPress</c> and
    /// <c>KeyRelease</c>, both of which are <see cref="XKeyEvent"/>.
    /// </para>
    /// <para>
    /// <b>The down flag is what stops a held chord becoming a burst.</b> With detectable auto-repeat
    /// on, the server sends repeat <c>KeyPress</c> events with no intervening <c>KeyRelease</c>, so
    /// a chord that is already down is a repeat. Where the server has no XKB and the setting was
    /// refused, the flag cannot tell the two apart and the press is raised — which is exactly the
    /// case <c>GlobalHotkeyGate</c> exists to absorb.
    /// </para>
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
            foreach (var mask in _modifierMasks)
            {
                NativeMethodsX11.XUngrabKey(_display, (int)keycode, mask, _rootWindow);
            }
        }

        NativeMethodsX11.XSync(_display, discard: false);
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
