using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Windows;

/// <summary>Fixed-size buffer for <c>MONITORINFOEXW.szDevice</c>, which is <c>WCHAR[32]</c>.</summary>
/// <remarks>
/// An inline array of <c>ushort</c> rather than a marshalled string or <c>char</c>, because
/// <c>LibraryImport</c> needs a blittable struct and neither <c>ByValTStr</c> nor <c>char</c> is blittable.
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
/// <c>LibraryImport</c> throughout so the stubs are generated at compile time and every signature is proven
/// blittable; <c>EnumDisplayMonitors</c> takes an unmanaged function pointer for the same reason.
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
    /// Restores the shell after a background capture without taking the foreground: Avalonia's
    /// <c>Maximized</c> maps to <c>SW_MAXIMIZE</c>, which activates and pulls the shell in front of the user's
    /// work, and <c>SW_SHOWNA</c> leaves it minimised.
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
