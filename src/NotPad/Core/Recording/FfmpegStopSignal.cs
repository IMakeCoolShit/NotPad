using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Recording;

/// <summary>Asks a long-running capture ffmpeg to finish its output cleanly, and kills it only if it will not.</summary>
/// <remarks>
/// <para>
/// On Windows ffmpeg reads its interactive keys with <c>_kbhit</c>, which only sees a real console, so a <c>q</c> on
/// a redirected stdin is never noticed and every stop used to run out the grace period. A Ctrl+C delivered to its
/// hidden console is what it does honour. Elsewhere the <c>q</c> works, because stdin is polled with <c>select</c>.
/// Both are always sent.
/// </para>
/// </remarks>
internal static partial class FfmpegStopSignal
{
    private const uint CTRL_C_EVENT = 0;
    private const string STOP_KEY = "q";
    private const string KERNEL32 = "kernel32.dll";

    /// <summary>Sends Ctrl+C (Windows) and <c>q</c>. Callers that may be asked twice guard it themselves.</summary>
    public static void Signal(Process process, ILogSink log, string ownerName)
    {
        if (process.HasExited)
        {
            return;
        }

        var asked = OperatingSystem.IsWindows() && TrySendCtrlC(process.Id, log, ownerName);

        // Also the q: ffmpeg polls a piped stdin with PeekNamedPipe, so both routes are read
        // when the main loop is free to read anything at all.
        try
        {
            process.StandardInput.Write(STOP_KEY);
            process.StandardInput.Flush();
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Already gone; the wait sees it.
        }

        log.Info($"{ownerName} - stop requested - CtrlC={asked}");
    }

    /// <summary>Signals, waits up to <paramref name="grace"/> for the exit, then kills. True when it had to be killed.</summary>
    public static async Task<bool> StopAsync(Process process, TimeSpan grace, ILogSink log, string ownerName)
    {
        if (process.HasExited)
        {
            return false;
        }

        Signal(process, log, ownerName);
        using CancellationTokenSource timeout = new(grace);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return false;
        }
        catch (OperationCanceledException)
        {
            log.Warn($"{ownerName} - ffmpeg ignored the stop request and was killed.");
            FfmpegProcess.TryKill(process);
            await process.WaitForExitAsync(CancellationToken.None);
            return true;
        }
    }

    /// <summary>Delivers Ctrl+C to the child's own console without taking one ourselves for longer than the call.</summary>
    [SupportedOSPlatform("windows")]
    private static bool TrySendCtrlC(int processId, ILogSink log, string ownerName)
    {
        try
        {
            var freed = FreeConsole();
            var freeError = Marshal.GetLastWin32Error();
            if (!AttachConsole((uint)processId))
            {
                log.Warn($"{ownerName} - AttachConsole failed. Error={Marshal.GetLastWin32Error()} PriorFree={freed}/{freeError}");
                return false;
            }

            try
            {
                // Ignore the event in this process: attaching shares the console, and the event is
                // broadcast to every process on it. The ignore stays on for good: delivery is
                // asynchronous, and lifting it straight after the call let the event land on an
                // unprotected process, which exited mid-stop and lost the recording.
                var ignored = SetConsoleCtrlHandler(IntPtr.Zero, true);
                var sent = GenerateConsoleCtrlEvent(CTRL_C_EVENT, 0);
                if (!sent)
                {
                    log.Warn($"{ownerName} - GenerateConsoleCtrlEvent failed. Error={Marshal.GetLastWin32Error()} Ignore={ignored}");
                }

                return sent;
            }
            finally
            {
                FreeConsole();
            }
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            log.Warn($"{ownerName} - Ctrl+C unavailable. Error={exception.Message}");
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    [LibraryImport(KERNEL32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(uint dwProcessId);

    [SupportedOSPlatform("windows")]
    [LibraryImport(KERNEL32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();

    [SupportedOSPlatform("windows")]
    [LibraryImport(KERNEL32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetConsoleCtrlHandler(IntPtr handlerRoutine, [MarshalAs(UnmanagedType.Bool)] bool add);

    [SupportedOSPlatform("windows")]
    [LibraryImport(KERNEL32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint dwCtrlEvent, uint dwProcessGroupId);
}
