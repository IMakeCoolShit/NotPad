using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Linux;

/// <summary>The one absorbing X error handler this process installs, and what it has absorbed.</summary>
/// <remarks>
/// <para>
/// <b>Xlib's default handler prints to stderr and calls <c>exit()</c>.</b> A <c>BadMatch</c> from
/// capturing a window that vanished mid-grab, or a <c>BadAccess</c> from asking for a chord another
/// application already owns, would therefore terminate the application and take every unsaved note
/// with it. Absorbing them is not optional.
/// </para>
/// <para>
/// <b>There can only be one.</b> <c>XSetErrorHandler</c> is process-wide, so this is a static with
/// an idempotent installer that both X11 users — the screen capture backend and the hotkey backend
/// — call before their first request. It used to live inside <see cref="X11ScreenCapture"/>, which
/// meant a hotkey grab issued before anything had probed capture ran under the default handler:
/// the ordinary outcome of a chord collision was then the loss of the user's unsaved work.
/// </para>
/// <para>
/// <b>It counts what it swallowed.</b> A counter cannot be a log call: this runs on Xlib's stack
/// from unmanaged code, where allocating or taking a lock is not safe. The count is also the only
/// signal a passive key grab offers — <c>XGrabKey</c> reports its refusal asynchronously and has
/// no return value — so the hotkey backend reads it across an <c>XSync</c> to find out whether its
/// grabs were accepted.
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
    /// <para>
    /// Swallowing the error is the point: a <c>BadMatch</c> from grabbing a window that closed
    /// mid-capture must cost one frame, not the user's unsaved notes. The failure still surfaces —
    /// <c>XGetImage</c> returns null and <c>X11ScreenCapture.Capture</c> throws a
    /// <see cref="ScreenCaptureException"/> that names the region, and a refused
    /// <c>XGrabKey</c> moves <see cref="SuppressedErrorCount"/>, which the hotkey backend reads.
    /// </para>
    /// <para>
    /// <b>It counts rather than logs.</b> This runs on Xlib's stack from unmanaged code, where
    /// allocating or taking a lock is not safe, so an <c>ILogSink</c> call here would be a
    /// deadlock waiting for a busy session.
    /// </para>
    /// </remarks>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnX11Error(nint display, nint errorEvent)
    {
        Interlocked.Increment(ref _suppressedErrorCount);
        return 0;
    }
}
