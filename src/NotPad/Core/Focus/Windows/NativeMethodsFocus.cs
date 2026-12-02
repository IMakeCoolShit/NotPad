using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NotPad.Core.Capture.Windows;

namespace NotPad.Core.Focus.Windows;

/// <summary>The Windows point: a screen position in physical pixels.</summary>
/// <remarks>A companion of <see cref="NativeMethodsFocus"/>, kept in its file because nothing else uses it.</remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct POINT
{
    public int x;
    public int y;
}

/// <summary>Source-generated P/Invoke for reading and handing back the foreground window.</summary>
/// <remarks>
/// <c>LibraryImport</c>, matching <c>NotPad.Core.Hotkeys.Windows.NativeMethodsWin32</c>. <c>RECT</c> is reused from
/// the capture subsystem rather than declared twice.
/// </remarks>
[SupportedOSPlatform("windows")]
internal static partial class NativeMethodsFocus
{
    /// <summary>Lets any process take the foreground once, the argument to <see cref="AllowSetForegroundWindow"/>.</summary>
    internal const uint ASFW_ANY = 0xFFFFFFFF;

    private const string USER32 = "user32.dll";

    /// <summary>The window the user is working in; zero when there is none (a desktop switch, a lock screen).</summary>
    [LibraryImport(USER32)]
    internal static partial nint GetForegroundWindow();

    /// <summary>Asks for <paramref name="hWnd"/> to come forward; Windows may refuse if this process lacks the right.</summary>
    [LibraryImport(USER32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetForegroundWindow(nint hWnd);

    /// <summary>False once the window has been destroyed; handles are reused, so this is a best-effort check.</summary>
    [LibraryImport(USER32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool IsWindow(nint hWnd);

    /// <summary>The thread that created the window, and through <paramref name="processId"/> its process.</summary>
    [LibraryImport(USER32, SetLastError = true)]
    internal static partial uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    /// <summary>Passes this process's right to set the foreground on to <paramref name="processId"/>.</summary>
    [LibraryImport(USER32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AllowSetForegroundWindow(uint processId);

    /// <summary>The mouse position in screen coordinates.</summary>
    [LibraryImport(USER32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetCursorPos(out POINT point);

    /// <summary>The window's bounds in screen coordinates.</summary>
    [LibraryImport(USER32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetWindowRect(nint hWnd, out RECT rect);
}
