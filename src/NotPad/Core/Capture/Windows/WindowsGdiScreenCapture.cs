using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Windows;

/// <summary>GDI screen capture: <c>BitBlt</c> from the screen DC into a cached DIB section.</summary>
/// <remarks>
/// <para>
/// The DIB is cached across frames and rebuilt only when the region changes size, because allocating an
/// 8 MB surface per frame costs more than the capture. It is top-down (negative <c>biHeight</c>) so rows
/// need no flip, and alpha is forced to 0xFF because GDI leaves that byte undefined.
/// </para>
/// <para>
/// Every handle belongs to the creating thread, so an instance is created, used and disposed on one thread.
/// </para>
/// </remarks>
[SupportedOSPlatform("windows")]
internal sealed class WindowsGdiScreenCapture : IScreenCapture
{
    private const uint OPAQUE_ALPHA_MASK = 0xFF000000u;

    /// <summary>
    /// Enumeration state keyed by a token passed through the native callback. A static dictionary
    /// rather than a <see cref="GCHandle"/> because <c>[UnmanagedCallersOnly]</c> forbids
    /// anything but blittable arguments, and a long token is the simplest blittable key that
    /// cannot be confused with a pointer.
    /// </summary>
    private static readonly ConcurrentDictionary<long, List<CaptureDisplay>> _enumerationBuffers = new();

    private static long _nextEnumerationToken;

    private nint _screenDeviceContext;
    private nint _memoryDeviceContext;
    private nint _dibSection;
    private nint _dibPixels;
    private nint _previousDibSelection;
    private int _dibWidth;
    private int _dibHeight;
    private bool _disposed;

    public bool IsSupported => true;

    public string? UnsupportedReason => null;

    public bool IsLikelyXWayland => false;

    public IReadOnlyList<CaptureDisplay> GetDisplays()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var token = Interlocked.Increment(ref _nextEnumerationToken);
        List<CaptureDisplay> displays = [];

        if (!_enumerationBuffers.TryAdd(token, displays))
        {
            throw new ScreenCaptureException("Two display enumerations were issued the same token.");
        }

        try
        {
            unsafe
            {
                if (!NativeMethodsWin32.EnumDisplayMonitors(0, 0, &OnMonitorEnumerated, (nint)token))
                {
                    throw new ScreenCaptureException(
                        $"EnumDisplayMonitors failed. Win32 error {Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture)}.");
                }
            }
        }
        finally
        {
            _enumerationBuffers.TryRemove(token, out _);
        }

        return displays;
    }

    public CaptureRegion GetVirtualScreenBounds()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        return new CaptureRegion(
            NativeMethodsWin32.GetSystemMetrics(NativeMethodsWin32.SM_XVIRTUALSCREEN),
            NativeMethodsWin32.GetSystemMetrics(NativeMethodsWin32.SM_YVIRTUALSCREEN),
            NativeMethodsWin32.GetSystemMetrics(NativeMethodsWin32.SM_CXVIRTUALSCREEN),
            NativeMethodsWin32.GetSystemMetrics(NativeMethodsWin32.SM_CYVIRTUALSCREEN));
    }

    public CapturedFrame Capture(CaptureRegion region)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (region.IsEmpty)
        {
            throw new ScreenCaptureException($"Cannot capture an empty region: {region.Width}x{region.Height}.");
        }

        EnsureDeviceContexts();
        EnsureDibSection(region.Width, region.Height);

        if (!NativeMethodsWin32.BitBlt(
                _memoryDeviceContext, 0, 0, region.Width, region.Height,
                _screenDeviceContext, region.X, region.Y,
                NativeMethodsWin32.SRCCOPY | NativeMethodsWin32.CAPTUREBLT))
        {
            throw new ScreenCaptureException(
                $"BitBlt failed for {region.Width}x{region.Height} at ({region.X}, {region.Y}). "
                + $"Win32 error {Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture)}.");
        }

        CapturedFrame frame = new(region.Width, region.Height, region.Width * CapturedFrame.BYTES_PER_PIXEL);

        try
        {
            CopyOpaque(_dibPixels, frame);
            return frame;
        }
        catch
        {
            // The pooled buffer must go back even when the copy fails, or the pool quietly loses
            // 8 MB per failure until the process runs out of memory.
            frame.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseDibSection();

        if (_memoryDeviceContext != 0)
        {
            NativeMethodsWin32.DeleteDC(_memoryDeviceContext);
            _memoryDeviceContext = 0;
        }

        if (_screenDeviceContext != 0)
        {
            NativeMethodsWin32.ReleaseDC(0, _screenDeviceContext);
            _screenDeviceContext = 0;
        }
    }

    /// <summary>Copies the DIB into the pooled frame, forcing every alpha byte to opaque.</summary>
    /// <remarks>
    /// Both surfaces are tightly packed 32bpp of the same width, so the picture is one contiguous run and the
    /// OR can go a vector at a time (about 4x faster than scalar on the capture thread). <see cref="Vector{T}"/>
    /// picks the register width at run time; the scalar tail covers the remainder.
    /// </remarks>
    private static unsafe void CopyOpaque(nint source, CapturedFrame frame)
    {
        var totalPixels = frame.Width * frame.Height;
        var sourcePixels = (uint*)source;

        fixed (byte* destinationStart = frame.Span)
        {
            var destinationPixels = (uint*)destinationStart;

            var mask = new Vector<uint>(OPAQUE_ALPHA_MASK);
            var lanes = Vector<uint>.Count;
            var index = 0;

            for (; index <= totalPixels - lanes; index += lanes)
            {
                var pixels = Unsafe.ReadUnaligned<Vector<uint>>(sourcePixels + index);
                Unsafe.WriteUnaligned(destinationPixels + index, pixels | mask);
            }

            for (; index < totalPixels; index++)
            {
                destinationPixels[index] = sourcePixels[index] | OPAQUE_ALPHA_MASK;
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int OnMonitorEnumerated(nint monitor, nint deviceContext, RECT* clipRectangle, nint userData)
    {
        if (!_enumerationBuffers.TryGetValue((long)userData, out var displays))
        {
            // The enumeration was abandoned. Returning 1 continues rather than aborting, because
            // aborting would make EnumDisplayMonitors report failure for a caller that no longer
            // exists.
            return 1;
        }

        MONITORINFOEXW info = default;
        info.cbSize = (uint)sizeof(MONITORINFOEXW);

        if (!NativeMethodsWin32.GetMonitorInfo(monitor, ref info))
        {
            return 1;
        }

        var bounds = new CaptureRegion(
            info.rcMonitor.left,
            info.rcMonitor.top,
            info.rcMonitor.right - info.rcMonitor.left,
            info.rcMonitor.bottom - info.rcMonitor.top);

        var deviceName = ReadDeviceName(ref info);
        var isPrimary = (info.dwFlags & NativeMethodsWin32.MONITORINFOF_PRIMARY) != 0;
        var displayNumber = displays.Count + 1;

        displays.Add(new CaptureDisplay(
            deviceName,
            $"Display {displayNumber.ToString(CultureInfo.InvariantCulture)} ({bounds.Width.ToString(CultureInfo.InvariantCulture)}x{bounds.Height.ToString(CultureInfo.InvariantCulture)})",
            bounds,
            isPrimary));

        return 1;
    }

    /// <summary>Reads the null-terminated <c>WCHAR[32]</c> device name out of the inline array.</summary>
    private static string ReadDeviceName(ref MONITORINFOEXW info)
    {
        var characters = MemoryMarshal.CreateReadOnlySpan(
            ref Unsafe.As<DeviceNameBuffer, char>(ref info.szDevice),
            NativeMethodsWin32.CCHDEVICENAME);

        // The buffer stores UTF-16 code units as ushort for blittability; reinterpreting them as
        // char above is a view change, not a conversion.

        var terminator = characters.IndexOf('\0');
        return new string(terminator < 0 ? characters : characters.Slice(0, terminator));
    }

    private void EnsureDeviceContexts()
    {
        if (_screenDeviceContext == 0)
        {
            _screenDeviceContext = NativeMethodsWin32.GetDC(0);

            if (_screenDeviceContext == 0)
            {
                throw new ScreenCaptureException(
                    $"GetDC failed for the screen. Win32 error {Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture)}.");
            }
        }

        if (_memoryDeviceContext == 0)
        {
            _memoryDeviceContext = NativeMethodsWin32.CreateCompatibleDC(_screenDeviceContext);

            if (_memoryDeviceContext == 0)
            {
                throw new ScreenCaptureException(
                    $"CreateCompatibleDC failed. Win32 error {Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture)}.");
            }
        }
    }

    private void EnsureDibSection(int width, int height)
    {
        if (_dibSection != 0 && _dibWidth == width && _dibHeight == height)
        {
            return;
        }

        ReleaseDibSection();

        BITMAPINFO info = default;
        info.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
        info.bmiHeader.biWidth = width;

        // Negative height means top-down, which is what removes the per-frame row flip.
        info.bmiHeader.biHeight = -height;
        info.bmiHeader.biPlanes = 1;
        info.bmiHeader.biBitCount = NativeMethodsWin32.BITS_PER_PIXEL;
        info.bmiHeader.biCompression = NativeMethodsWin32.BI_RGB;

        _dibSection = NativeMethodsWin32.CreateDIBSection(
            _memoryDeviceContext, ref info, NativeMethodsWin32.DIB_RGB_COLORS, out _dibPixels, 0, 0);

        if (_dibSection == 0 || _dibPixels == 0)
        {
            _dibSection = 0;
            _dibPixels = 0;

            throw new ScreenCaptureException(
                $"CreateDIBSection failed for {width.ToString(CultureInfo.InvariantCulture)}x{height.ToString(CultureInfo.InvariantCulture)}. "
                + $"Win32 error {Marshal.GetLastWin32Error().ToString(CultureInfo.InvariantCulture)}.");
        }

        _previousDibSelection = NativeMethodsWin32.SelectObject(_memoryDeviceContext, _dibSection);
        _dibWidth = width;
        _dibHeight = height;
    }

    private void ReleaseDibSection()
    {
        if (_dibSection == 0)
        {
            return;
        }

        // The DIB cannot be deleted while it is selected into the memory DC, so the previous
        // object goes back first. Skipping this leaks the surface on every region change.
        if (_previousDibSelection != 0 && _memoryDeviceContext != 0)
        {
            NativeMethodsWin32.SelectObject(_memoryDeviceContext, _previousDibSelection);
            _previousDibSelection = 0;
        }

        NativeMethodsWin32.DeleteObject(_dibSection);

        _dibSection = 0;
        _dibPixels = 0;
        _dibWidth = 0;
        _dibHeight = 0;
    }
}
