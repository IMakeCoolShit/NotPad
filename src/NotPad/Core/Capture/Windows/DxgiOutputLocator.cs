using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Windows;

/// <summary>Finds which DXGI adapter and output show a region, for ffmpeg's Desktop Duplication grabber.</summary>
/// <remarks>
/// <para>
/// <c>ddagrab</c> takes an output index <i>on one adapter</i>, and ffmpeg's D3D11 device defaults
/// to adapter 0. The old code used the index in the GDI monitor list, which is the same thing only
/// on a single-GPU machine: on a laptop whose panel hangs off the iGPU while NVENC sits on the
/// dGPU, it captured the wrong screen or failed to open. Enumerating DXGI directly gives the
/// adapter index for <c>-init_hw_device d3d11va=dda:N</c>, the output index on it, and the
/// adapter's vendor, which decides whether the encoder can take the GPU frames as they are.
/// </para>
/// <para>
/// Called through raw vtable slots rather than a COM interop package: five calls do not justify
/// a dependency, and <c>LibraryImport</c> plus function pointers keep it trimming- and AOT-safe.
/// Any failure yields an empty list, and the caller falls back to the CPU grabber.
/// </para>
/// </remarks>
internal static unsafe partial class DxgiOutputLocator
{
    private const int DXGI_ERROR_NOT_FOUND = unchecked((int)0x887A0002);

    /// <summary>A few adapters and a few outputs each; the bound only stops a broken driver looping.</summary>
    private const uint MAX_ENUMERATION = 16;

    private const int SLOT_RELEASE = 2;
    private const int SLOT_FACTORY_ENUM_ADAPTERS1 = 12;
    private const int SLOT_ADAPTER_ENUM_OUTPUTS = 7;
    private const int SLOT_ADAPTER_GET_DESC1 = 10;
    private const int SLOT_OUTPUT_GET_DESC = 7;

    /// <summary>DXGI_ADAPTER_DESC1 is 304 bytes on x64; the buffer is larger so no layout change can overrun it.</summary>
    private const int ADAPTER_DESC_BYTES = 512;
    private const int ADAPTER_VENDOR_OFFSET = 256;

    /// <summary>DXGI_OUTPUT_DESC: WCHAR DeviceName[32], RECT DesktopCoordinates, BOOL AttachedToDesktop, rotation, HMONITOR.</summary>
    private const int OUTPUT_DESC_BYTES = 128;
    private const int OUTPUT_NAME_CHARS = 32;
    private const int OUTPUT_RECT_OFFSET = 64;
    private const int OUTPUT_ATTACHED_OFFSET = 80;

    private static readonly Guid _factory1Iid = new("770aae78-f26f-4dba-a829-253c83d1b387");

    /// <summary>Every attached output on every adapter, in DXGI order. Empty on any failure (logged).</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<DxgiOutput> Enumerate(ILogSink log)
    {
        List<DxgiOutput> outputs = [];
        nint factory = 0;
        try
        {
            var hr = CreateDXGIFactory1(in _factory1Iid, out factory);
            if (hr < 0)
            {
                log.Warn($"DxgiOutputLocator - CreateDXGIFactory1 failed. HResult=0x{hr:X8}");
                return [];
            }

            for (uint adapterIndex = 0; adapterIndex < MAX_ENUMERATION; adapterIndex++)
            {
                nint adapter = 0;
                hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(factory, SLOT_FACTORY_ENUM_ADAPTERS1))(factory, adapterIndex, &adapter);
                if (hr == DXGI_ERROR_NOT_FOUND)
                {
                    break;
                }

                if (hr < 0)
                {
                    log.Warn($"DxgiOutputLocator - EnumAdapters1 failed. Adapter={adapterIndex} HResult=0x{hr:X8}");
                    break;
                }

                try
                {
                    AddOutputs(adapter, (int)adapterIndex, outputs, log);
                }
                finally
                {
                    Release(adapter);
                }
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            log.Warn($"DxgiOutputLocator - DXGI unavailable. Error={exception.Message}");
            return [];
        }
        finally
        {
            Release(factory);
        }

        return outputs;
    }

    /// <summary>The output that shows the whole region: by device name first, then by bounds. Null when none does.</summary>
    public static DxgiOutput? Match(IReadOnlyList<DxgiOutput> outputs, CaptureDisplay display, CaptureRegion region)
    {
        DxgiOutput? byBounds = null;
        foreach (var output in outputs)
        {
            if (string.Equals(output.DeviceName, display.Id, StringComparison.OrdinalIgnoreCase))
            {
                return Contains(output.DesktopBounds, region) ? output : null;
            }

            if (byBounds == null && output.DesktopBounds == display.Bounds)
            {
                byBounds = output;
            }
        }

        return byBounds != null && Contains(byBounds.DesktopBounds, region) ? byBounds : null;
    }

    private static bool Contains(CaptureRegion bounds, CaptureRegion region) =>
        region.X >= bounds.X && region.Y >= bounds.Y && region.Right <= bounds.Right && region.Bottom <= bounds.Bottom;

    [SupportedOSPlatform("windows")]
    private static void AddOutputs(nint adapter, int adapterIndex, List<DxgiOutput> outputs, ILogSink log)
    {
        var adapterDesc = stackalloc byte[ADAPTER_DESC_BYTES];
        var hr = ((delegate* unmanaged[Stdcall]<nint, byte*, int>)Slot(adapter, SLOT_ADAPTER_GET_DESC1))(adapter, adapterDesc);
        var vendor = hr < 0 ? 0u : *(uint*)(adapterDesc + ADAPTER_VENDOR_OFFSET);

        var outputDesc = stackalloc byte[OUTPUT_DESC_BYTES];
        for (uint outputIndex = 0; outputIndex < MAX_ENUMERATION; outputIndex++)
        {
            nint output = 0;
            hr = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(adapter, SLOT_ADAPTER_ENUM_OUTPUTS))(adapter, outputIndex, &output);
            if (hr == DXGI_ERROR_NOT_FOUND)
            {
                return;
            }

            if (hr < 0)
            {
                log.Warn($"DxgiOutputLocator - EnumOutputs failed. Adapter={adapterIndex} Output={outputIndex} HResult=0x{hr:X8}");
                return;
            }

            try
            {
                new Span<byte>(outputDesc, OUTPUT_DESC_BYTES).Clear();
                hr = ((delegate* unmanaged[Stdcall]<nint, byte*, int>)Slot(output, SLOT_OUTPUT_GET_DESC))(output, outputDesc);
                if (hr < 0 || *(int*)(outputDesc + OUTPUT_ATTACHED_OFFSET) == 0)
                {
                    continue;
                }

                var name = new string((char*)outputDesc, 0, OUTPUT_NAME_CHARS).TrimEnd('\0');
                var rect = (int*)(outputDesc + OUTPUT_RECT_OFFSET);
                CaptureRegion bounds = new(rect[0], rect[1], rect[2] - rect[0], rect[3] - rect[1]);
                outputs.Add(new DxgiOutput(adapterIndex, (int)outputIndex, name, bounds, vendor));
            }
            finally
            {
                Release(output);
            }
        }
    }

    private static nint Slot(nint comObject, int slot) => (*(nint**)comObject)[slot];

    [SupportedOSPlatform("windows")]
    private static void Release(nint comObject)
    {
        if (comObject != 0)
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(comObject, SLOT_RELEASE))(comObject);
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(in Guid riid, out nint factory);
}
