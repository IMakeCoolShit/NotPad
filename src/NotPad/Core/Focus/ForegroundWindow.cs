using NotPad.Core.Focus.Windows;

namespace NotPad.Core.Focus;

/// <summary>Remembers which application the user was in, and hands the foreground back to it afterwards.</summary>
/// <remarks>
/// <para>
/// <b>Why it works after the hotkey.</b> Windows lets a process set the foreground only if it received the last input
/// event or already owns the foreground. A <c>WM_HOTKEY</c> counts as input to this process, so the quick-note box may
/// come forward and, once it is the foreground, may hand the foreground back with <see cref="TryRestore"/>.
/// </para>
/// <para>
/// <b>Limitations.</b> Restoring is best effort: a window can close while the box is open (handles are then checked
/// with <c>IsWindow</c>, which a reused handle can fool), an elevated window cannot be brought forward from a normal
/// process, and Windows may flash the taskbar button instead of switching. Each failure leaves the user where Windows
/// put them, never anywhere worse.
/// </para>
/// <para>
/// <b>Linux does nothing, on purpose.</b> X11 and Wayland window managers own focus policy, and a client that fights
/// them gets ignored or penalised; closing the box lets the window manager return focus as it sees fit.
/// </para>
/// </remarks>
internal static class ForegroundWindow
{
    /// <summary>The foreground window, or zero when it belongs to this process, is unknown, or this is not Windows.</summary>
    public static nint Capture()
    {
        if (!OperatingSystem.IsWindows())
        {
            return 0;
        }

        var window = NativeMethodsFocus.GetForegroundWindow();
        if (window == 0)
        {
            return 0;
        }

        _ = NativeMethodsFocus.GetWindowThreadProcessId(window, out var processId);
        return processId == (uint)Environment.ProcessId ? 0 : window;
    }

    /// <summary>Brings <paramref name="window"/> back to the foreground.</summary>
    /// <returns>False for zero, a window that no longer exists, or a refusal by Windows.</returns>
    public static bool TryRestore(nint window)
    {
        if (!OperatingSystem.IsWindows() || window == 0 || !NativeMethodsFocus.IsWindow(window))
        {
            return false;
        }

        return NativeMethodsFocus.SetForegroundWindow(window);
    }

    /// <summary>Lets the running copy take the foreground when a second copy (launched by the user) forwards to it.</summary>
    public static void AllowAnyToTakeForeground()
    {
        if (OperatingSystem.IsWindows())
        {
            _ = NativeMethodsFocus.AllowSetForegroundWindow(NativeMethodsFocus.ASFW_ANY);
        }
    }

    /// <summary>The mouse position in physical screen pixels; false off Windows or on failure.</summary>
    public static bool TryGetCursorPosition(out int x, out int y)
    {
        if (OperatingSystem.IsWindows() && NativeMethodsFocus.GetCursorPos(out var point))
        {
            x = point.x;
            y = point.y;
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }

    /// <summary>The centre of <paramref name="window"/> in physical screen pixels; false for zero, off Windows or on failure.</summary>
    public static bool TryGetWindowCentre(nint window, out int x, out int y)
    {
        if (OperatingSystem.IsWindows() && window != 0 && NativeMethodsFocus.GetWindowRect(window, out var rect))
        {
            x = rect.left + ((rect.right - rect.left) / 2);
            y = rect.top + ((rect.bottom - rect.top) / 2);
            return true;
        }

        x = 0;
        y = 0;
        return false;
    }
}
