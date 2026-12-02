using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Hotkeys.Windows;

/// <summary>Source-generated P/Invoke for the system-wide hotkey registration.</summary>
/// <remarks>
/// <para>
/// <c>LibraryImport</c> rather than <c>DllImport</c>, matching
/// <c>NotPad.Core.Capture.Windows.NativeMethodsWin32</c>: the marshalling stubs are generated
/// at compile time, so there is nothing to trim away and every signature is provably blittable.
/// </para>
/// <para>
/// <b>The simple name is shared with the capture subsystem's own <c>NativeMethodsWin32</c>, and
/// only the namespace tells them apart.</b> That is the established shape in this repository —
/// <c>Core/&lt;Feature&gt;/&lt;Platform&gt;/NativeMethods&lt;Platform&gt;.cs</c> with the namespace
/// following the folder — and following it is what keeps the layout predictable. The rejected
/// alternative was adding these two imports to the capture file, which puts hotkey machinery inside
/// the capture subsystem where it has no business being. No file needs both, so no file has an
/// ambiguous <c>using</c>.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static partial class NativeMethodsWin32
{
    /// <summary>Posted to the registering window when a registered chord is pressed.</summary>
    internal const uint WM_HOTKEY = 0x0312;

    internal const uint MOD_CONTROL = 0x0002;
    internal const uint MOD_SHIFT = 0x0004;

    /// <summary>Stops a held chord repeating. The X11 equivalent is detectable auto-repeat.</summary>
    internal const uint MOD_NOREPEAT = 0x4000;

    /// <summary>Virtual-key code for the top-row <c>1</c>. The numeric-pad key is a different code.</summary>
    internal const uint VK_1 = 0x31;

    /// <summary>Virtual-key code for the top-row <c>2</c>.</summary>
    internal const uint VK_2 = 0x32;

    /// <summary>Virtual-key code for the top-row <c>3</c>.</summary>
    internal const uint VK_3 = 0x33;

    /// <summary>What <c>GetLastError</c> returns when another application already owns the chord.</summary>
    internal const int ERROR_HOTKEY_ALREADY_REGISTERED = 1409;

    private const string USER32 = "user32.dll";

    /// <summary>
    /// Takes <paramref name="vk"/> plus <paramref name="fsModifiers"/> away from every other
    /// application on the desktop, for as long as the registration holds.
    /// </summary>
    /// <remarks>
    /// Must be called from the thread that owns <paramref name="hWnd"/>'s message queue, which is
    /// the Avalonia UI thread. <c>SetLastError</c> is on because the failure code is the whole
    /// message: 1409 is "somebody else has it" and anything else is worth reporting verbatim.
    /// </remarks>
    [LibraryImport(USER32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    /// <summary>Gives the chord back. Windows also does this when the window is destroyed.</summary>
    [LibraryImport(USER32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool UnregisterHotKey(nint hWnd, int id);
}
