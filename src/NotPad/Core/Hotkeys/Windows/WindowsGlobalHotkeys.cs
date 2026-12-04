using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Hotkeys.Windows;

/// <summary>Takes the requested chords machine-wide with <c>RegisterHotKey</c>.</summary>
/// <remarks>
/// A registered chord produces only <c>WM_HOTKEY</c>, no <c>WM_KEYDOWN</c>, so the in-window key bindings
/// stay in XAML as the working path whenever registration is refused. Register and unregister must run on
/// the thread owning the window's message queue, which is the Avalonia UI thread. A chord owned by another
/// application is an expected outcome, returned as a <see cref="GlobalHotkeyRegistration"/>, never thrown.
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsGlobalHotkeys(ILogSink log) : IGlobalHotkeyBackend
{
    private readonly List<GlobalHotkey> _registered = [];

    private nint _windowHandle;
    private bool _disposed;

    public bool IsSupported => true;

    public string? UnsupportedReason => null;

    public event EventHandler<GlobalHotkey>? Pressed;

    public GlobalHotkeyRegistration Register(nint windowHandle, IReadOnlyCollection<GlobalHotkey> hotkeys)
    {
        _windowHandle = windowHandle;

        List<string> refusals = [];

        foreach (var hotkey in hotkeys)
        {
            if (TryRegister(hotkey, windowHandle, out var refusal))
            {
                _registered.Add(hotkey);
                continue;
            }

            refusals.Add(refusal);
        }

        if (refusals.Count == 0)
        {
            return GlobalHotkeyRegistration.Complete;
        }

        // Every chord refused is no system-wide shortcuts at all; some refused still leaves the
        // ones that were taken working, which the user should be told rather than left to discover.
        return new GlobalHotkeyRegistration(_registered.Count > 0, string.Join(" ", refusals));
    }

    public bool TryHandleNativeMessage(uint message, nint wParam)
    {
        if (message != NativeMethodsWin32.WM_HOTKEY || _disposed)
        {
            // A WM_HOTKEY already in the queue when UnregisterHotKey ran is still dispatched
            // afterwards, and the shell is in the middle of closing by then. Starting a ten-minute
            // recording on an application that is going away is the one outcome worth refusing.
            return false;
        }

        var hotkey = (GlobalHotkey)(int)wParam;

        if (!Enum.IsDefined(hotkey))
        {
            // Another component in this process may register its own hotkeys against the same
            // window one day. Claiming a message that is not ours would swallow it.
            log.Warn($"WindowsGlobalHotkeys - Ignored a WM_HOTKEY with an id this backend did not register. Id={wParam}");
            return false;
        }

        Pressed?.Invoke(this, hotkey);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        var released = 0;
        var refused = 0;

        foreach (var hotkey in _registered)
        {
            if (NativeMethodsWin32.UnregisterHotKey(_windowHandle, (int)hotkey))
            {
                released++;
                continue;
            }

            refused++;
        }

        _registered.Clear();

        // Not an error, and deliberately not logged as one: Windows frees a window's hotkeys when
        // the window is destroyed, so a refusal here is the ordinary shape of a late disposal after
        // the shell has already gone. It is still counted, because a run where nothing could be
        // released and the next launch cannot register is a run someone will need this line for.
        log.Info($"WindowsGlobalHotkeys - Released the chords. Released={released} AlreadyGone={refused}");
    }

    /// <summary>The virtual-key code each hotkey is bound to.</summary>
    /// <remarks>
    /// Zero for anything outside the enum, which <c>RegisterHotKey</c> refuses with an ordinary
    /// error rather than a crash. A throw here would turn a hotkey added to the enum and forgotten
    /// here into an application that will not start.
    /// </remarks>
    private static uint VirtualKeyFor(GlobalHotkey hotkey) => hotkey switch
    {
        GlobalHotkey.Screenshot => NativeMethodsWin32.VK_1,
        GlobalHotkey.ToggleRecording => NativeMethodsWin32.VK_2,
        GlobalHotkey.QuickCapture => NativeMethodsWin32.VK_3,
        _ => 0
    };

    private bool TryRegister(GlobalHotkey hotkey, nint windowHandle, out string refusal)
    {
        var taken = NativeMethodsWin32.RegisterHotKey(
            windowHandle,
            (int)hotkey,
            NativeMethodsWin32.MOD_CONTROL | NativeMethodsWin32.MOD_SHIFT | NativeMethodsWin32.MOD_NOREPEAT,
            VirtualKeyFor(hotkey));

        if (taken)
        {
            refusal = string.Empty;
            return true;
        }

        var error = Marshal.GetLastWin32Error();
        var chord = GlobalHotkeyChords.Describe(hotkey);
        var action = GlobalHotkeyChords.DescribeAction(hotkey);

        log.Warn($"WindowsGlobalHotkeys - Could not take a chord. Hotkey={hotkey} Chord={chord} Error={error}");

        // A chord registered by another application is taken from every window, including this one,
        // so the in-window binding does not work either. Any other error leaves the binding as fallback.
        refusal = error == NativeMethodsWin32.ERROR_HOTKEY_ALREADY_REGISTERED
            ? $"Another application already owns {chord}. While it does, that key combination does not reach "
              + $"{AppConstants.APP_NAME} at all — use the Capture menu for {action}, or close the other application."
            : $"{chord} ({action}) could not be taken as a system-wide shortcut (Windows error {error}), "
              + $"so it only works while {AppConstants.APP_NAME} has focus.";

        return false;
    }
}
