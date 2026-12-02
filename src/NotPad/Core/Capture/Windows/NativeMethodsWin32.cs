using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Windows;

/// <summary>Fixed-size buffer for <c>MONITORINFOEXW.szDevice</c>, which is <c>WCHAR[32]</c>.</summary>
/// <remarks>
/// <para>
/// An inline array rather than a marshalled string, because <c>LibraryImport</c> only accepts
/// blittable structs and a <c>[MarshalAs(ByValTStr)]</c> field would make the whole struct
/// non-blittable — which would force this one call back onto the reflection-based marshaller.
/// </para>
/// <para>
/// The element type is <c>ushort</c>, not <c>char</c>, for the same reason: under runtime
/// marshalling <c>char</c> is not blittable, since it can legally be marshalled as a single
/// ANSI byte. The bytes are identical; only the compiler's opinion of them differs.
/// </para>
/// </remarks>
[InlineArray(NativeMethodsWin32.CCHDEVICENAME)]
internal struct DeviceNameBuffer
{
    private ushort _element;
}

/// <summary>The Windows rectangle: edges, not a position and a size.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct RECT
{
    public int left;
    public int top;
    public int right;
    public int bottom;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BITMAPINFOHEADER
{
    public uint biSize;
    public int biWidth;

    /// <summary>Negative for a top-down DIB, which is what removes the row flip from the copy.</summary>
    public int biHeight;

    public ushort biPlanes;
    public ushort biBitCount;
    public uint biCompression;
    public uint biSizeImage;
    public int biXPelsPerMeter;
    public int biYPelsPerMeter;
    public uint biClrUsed;
    public uint biClrImportant;
}

/// <summary>
/// The header plus one colour-table entry. A 32-bit <c>BI_RGB</c> DIB has no colour table, but
/// <c>CreateDIBSection</c> reads a <c>BITMAPINFO</c>, so the trailing entry is present to keep
/// the struct the size the API expects rather than passing a bare header.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct BITMAPINFO
{
    public BITMAPINFOHEADER bmiHeader;
    public uint bmiColors;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MONITORINFOEXW
{
    public uint cbSize;
    public RECT rcMonitor;
    public RECT rcWork;
    public uint dwFlags;
    public DeviceNameBuffer szDevice;
}

/// <summary>Source-generated P/Invoke for the GDI screen-capture path.</summary>
/// <remarks>
/// <para>
/// <c>LibraryImport</c> rather than <c>DllImport</c> throughout: the marshalling stubs are
/// generated at compile time, so there is no runtime IL emission, nothing to trim away, and the
/// analyser can prove every signature is blittable. <c>EnumDisplayMonitors</c> takes an
/// unmanaged function pointer for the same reason — a managed delegate parameter would drag the
/// reflection marshaller back in for one call.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal static partial class NativeMethodsWin32
{
    internal const int CCHDEVICENAME = 32;

    internal const int SM_XVIRTUALSCREEN = 76;
    internal const int SM_YVIRTUALSCREEN = 77;
    internal const int SM_CXVIRTUALSCREEN = 78;
    internal const int SM_CYVIRTUALSCREEN = 79;

    internal const uint SRCCOPY = 0x00CC0020;

    /// <summary>Required to include layered windows — without it, tooltips and menus capture as holes.</summary>
    internal const uint CAPTUREBLT = 0x40000000;

    internal const uint BI_RGB = 0;
    internal const uint DIB_RGB_COLORS = 0;
    internal const ushort BITS_PER_PIXEL = 32;
    internal const uint MONITORINFOF_PRIMARY = 1;

    /// <summary>
    /// <c>ShowWindow</c> command that restores a minimised window to whatever it was before —
    /// maximised or normal — <b>without activating it</b>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This is what puts the shell back after a capture that a system-wide chord started while the
    /// user was in another application. Avalonia's <c>WindowState</c> setter maps
    /// <c>Maximized</c> to <c>SW_MAXIMIZE</c>, which activates: a background screenshot taken with
    /// the shell maximised behind the user's work therefore ended by pulling the shell in front of
    /// them, which is the one thing the feature exists not to do. Measured, not assumed —
    /// <c>SW_MAXIMIZE</c> takes the foreground, <c>SW_SHOWNA</c> leaves the window minimised, and
    /// this one restores the previous placement and leaves the foreground alone.
    /// </para>
    /// <para>
    /// It lives here rather than in the hotkey namespace because minimising and restoring the shell
    /// around a shot is a capture operation; the hotkey feature is only what made the unfocused
    /// case reachable.
    /// </para>
    /// </remarks>
    internal const int SW_SHOWNOACTIVATE = 4;

    private const string USER32 = "user32.dll";
    private const string GDI32 = "gdi32.dll";

    /// <summary>
    /// Returns whether the window was previously visible, which is not a success indicator: a
    /// minimised window is still <c>WS_VISIBLE</c>, so the caller has nothing to test.
    /// </summary>
    [LibraryImport(USER32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport(USER32, SetLastError = true)]
    internal static partial nint GetDC(nint hWnd);

    /// <summary>
    /// Declared as returning <c>bool</c> rather than the documented <c>int</c>. The value is a
    /// BOOL in all but name — 1 released, 0 did not — and typing it as <c>int</c> makes the
    /// analyser treat a discarded result as an ignored HRESULT.
    /// </summary>
    [LibraryImport(USER32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool ReleaseDC(nint hWnd, nint hDC);

    [LibraryImport(GDI32, SetLastError = true)]
    internal static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport(GDI32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteDC(nint hdc);

    [LibraryImport(GDI32, SetLastError = true)]
    internal static partial nint CreateDIBSection(
        nint hdc,
        ref BITMAPINFO pbmi,
        uint usage,
        out nint ppvBits,
        nint hSection,
        uint offset);

    [LibraryImport(GDI32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool DeleteObject(nint ho);

    [LibraryImport(GDI32)]
    internal static partial nint SelectObject(nint hdc, nint h);

    [LibraryImport(GDI32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool BitBlt(
        nint hdc,
        int x,
        int y,
        int cx,
        int cy,
        nint hdcSrc,
        int x1,
        int y1,
        uint rop);

    [LibraryImport(USER32)]
    internal static partial int GetSystemMetrics(int nIndex);

    [LibraryImport(USER32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool EnumDisplayMonitors(
        nint hdc,
        nint lprcClip,
        delegate* unmanaged[Stdcall]<nint, nint, RECT*, nint, int> lpfnEnum,
        nint dwData);

    [LibraryImport(USER32, EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetMonitorInfo(nint hMonitor, ref MONITORINFOEXW lpmi);
}
