using NotPad.Core.Focus.Windows;

namespace NotPad.Core.Focus;

/// <summary>Remembers which application the user was in, and hands the foreground back to it afterwards.</summary>
/// <remarks>
/// A <c>WM_HOTKEY</c> counts as input to this process, which is what lets the quick-note box take the foreground and
/// later hand it back with <see cref="TryRestore"/>. Restoring is best effort (closed or reused handles, elevated
/// windows). Linux does nothing: the window manager owns focus policy.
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
