using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Linux;

/// <summary>The one absorbing X error handler this process installs, and what it has absorbed.</summary>
/// <remarks>
/// <para>
/// Xlib's default handler calls <c>exit()</c>, so a <c>BadMatch</c> from a vanished window or a
/// <c>BadAccess</c> from a taken chord would kill the app with the user's unsaved notes. The handler is
/// process-wide, so both X11 users (capture and hotkeys) call the idempotent installer before their first
/// request.
/// </para>
/// <para>
/// It counts instead of logging because it runs on Xlib's stack, where allocating or locking is unsafe. The
/// count is also how the hotkey backend learns, across an <c>XSync</c>, whether <c>XGrabKey</c> was refused.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal static class X11ErrorTrap
{
    private static int _installed;
    private static long _suppressedErrorCount;

    /// <summary>X protocol errors absorbed since start, across every X client in this process.</summary>
    /// <remarks>
    /// Absorbing the error is necessary, because the default handler calls <c>exit()</c>; absorbing
    /// it invisibly is not. A non-zero count in a session where something looked wrong is the
    /// difference between "the toolkit is silently failing" and no evidence at all.
    /// </remarks>
    internal static long SuppressedErrorCount => Interlocked.Read(ref _suppressedErrorCount);

    /// <summary>Installs the handler if nothing has yet. Safe from any thread, any number of times.</summary>
    /// <remarks>
    /// The handler is process-wide in Xlib, so installing it per instance would be pointless churn
    /// on a shared global. The interlocked exchange is what makes a call from the hotkey thread and
    /// a call from a capture thread install exactly one handler between them.
    /// </remarks>
    internal static void EnsureInstalled()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0)
        {
            return;
        }

        unsafe
        {
            NativeMethodsX11.XSetErrorHandler(&OnX11Error);
        }
    }

    /// <summary>
    /// Absorbs an X protocol error instead of letting Xlib's default handler call <c>exit()</c>.
    /// </summary>
    /// <remarks>
    /// Swallowing is the point: a vanished window must cost one frame, not the process. The failure still
    /// surfaces (<c>XGetImage</c> returns null and capture throws <see cref="ScreenCaptureException"/>; a refused
    /// grab moves <see cref="SuppressedErrorCount"/>). It counts rather than logs: allocating or locking on
    /// Xlib's stack is unsafe.
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnX11Error(nint display, nint errorEvent)
    {
        Interlocked.Increment(ref _suppressedErrorCount);
        return 0;
    }
}
