using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Recording;

/// <summary>
/// While it lives, Windows wakes sleeping threads to the millisecond instead of on its usual 15.6 ms step, so a capture
/// loop asking for a frame every 33 ms gets one every 33 ms, not 31 one time and 47 the next.
/// </summary>
/// <remarks>Elsewhere sleeps are already fine-grained, and this does nothing.</remarks>
internal sealed partial class FineTimerScope : IDisposable
{
    private const uint PERIOD_MS = 1;

    private bool _active;

    private FineTimerScope(bool active) => _active = active;

    /// <summary>Asks for fine-grained sleeps until the scope is disposed.</summary>
    public static FineTimerScope Begin()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new FineTimerScope(active: false);
        }

        try
        {
            return new FineTimerScope(timeBeginPeriod(PERIOD_MS) == 0);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return new FineTimerScope(active: false);
        }
    }

    public void Dispose()
    {
        if (_active && OperatingSystem.IsWindows())
        {
            _active = false;
            _ = timeEndPeriod(PERIOD_MS);
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static partial uint timeBeginPeriod(uint uPeriod);

    [SupportedOSPlatform("windows")]
    [LibraryImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static partial uint timeEndPeriod(uint uPeriod);
}
