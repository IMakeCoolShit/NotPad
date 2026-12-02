using System.Runtime.Versioning;
using NotPad.Core.Capture.Linux;
using NotPad.Core.Capture.Windows;
using NotPad.Core.Imaging;

namespace NotPad.Core.Capture;

/// <summary>Picks the capture backend for the running platform and session. Never throws.</summary>
/// <remarks>
/// <para>
/// The connection is probed here, inside <see cref="Create"/>, rather than left until first use.
/// That means the caller learns immediately whether capture is possible and gets a sentence
/// explaining why not, which is what the Capture menu needs in order to disable itself with a
/// useful tooltip. Because every caller creates the backend on the thread that will use it
/// (capture objects are thread-affine), probing here still happens on the right thread.
/// </para>
/// <para>
/// <b>On Linux the Wayland portal backend is preferred whenever <c>$WAYLAND_DISPLAY</c> is
/// set.</b> That is the fix for black screenshots: under XWayland the X11 backend can only see X11
/// clients, so a native Wayland window — which today is most of them — captures as black. The X11
/// backend stays as the fallback for a pure X11 session, and for a Wayland session where the
/// portal is missing; in that second case it still reports
/// <c>IsLikelyXWayland</c>, and the one-time banner about black windows is once again true and
/// worth showing.
/// </para>
/// <para>
/// <b>Every failure becomes a value.</b> A missing <c>libX11</c>, a Wayland session with no portal
/// and no XWayland, and an unsupported operating system all produce an
/// <see cref="UnsupportedScreenCapture"/> carrying a reason. Nothing that happens in here reaches
/// the caller as an exception, because a factory that can throw forces a try/catch around every
/// menu build.
/// </para>
/// </remarks>
internal sealed class ScreenCaptureFactory(IImageCodec codec, IScreenCastTokenStore tokens, ILogSink log)
    : IScreenCaptureFactory
{
    public IScreenCapture Create(CaptureIntent intent = CaptureIntent.Screenshot)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return new WindowsGdiScreenCapture();
            }

            if (OperatingSystem.IsLinux())
            {
                return CreateLinuxCapture(intent);
            }

            return new UnsupportedScreenCapture(
                $"Screen capture is not implemented for {Environment.OSVersion.Platform}. "
                + "Everything else in the application works normally.");
        }
        catch (Exception ex)
        {
            // A last-resort boundary, and one of the few places a bare Exception catch is right:
            // the contract is that this method never throws, and honouring that is worth more
            // than propagating a failure whose only possible handling is the message below.
            log.Error("ScreenCaptureFactory - could not create a capture backend, capture is disabled for this session", ex);

            return new UnsupportedScreenCapture(
                $"Screen capture could not be initialised: {ex.GetType().Name}. Everything else in the application works normally.");
        }
    }

    [SupportedOSPlatform("linux")]
    private IScreenCapture CreateLinuxCapture(CaptureIntent intent)
    {
        var waylandDisplay = Environment.GetEnvironmentVariable(
            NativeMethodsX11.WAYLAND_DISPLAY_ENVIRONMENT_VARIABLE);

        string? portalReason = null;

        if (!string.IsNullOrEmpty(waylandDisplay))
        {
            WaylandPortalScreenCapture portal = new(intent, codec, tokens, log);

            if (portal.TryConnect(out portalReason))
            {
                return portal;
            }

            portal.Dispose();
            log.Warn($"ScreenCaptureFactory - the Wayland portal backend is unavailable - Reason={portalReason}");
        }

        X11ScreenCapture capture = new();

        if (capture.TryConnect(out var x11Reason))
        {
            return capture;
        }

        capture.Dispose();
        log.Warn($"ScreenCaptureFactory - X11 unavailable - Reason={x11Reason}");

        return new UnsupportedScreenCapture(CombineReasons(portalReason, x11Reason));
    }

    /// <summary>
    /// The sentence shown when neither route works, naming both so the user knows what to install.
    /// </summary>
    /// <remarks>
    /// Reporting only the X11 failure on a Wayland session used to send people looking for an X
    /// server they do not want and should not need. The portal is the thing to fix; X11 is the
    /// afterthought, so it is worded that way.
    /// </remarks>
    private static string CombineReasons(string? portalReason, string? x11Reason)
    {
        if (portalReason == null)
        {
            return x11Reason ?? "Screen capture is not available in this session.";
        }

        return x11Reason == null
            ? portalReason
            : $"{portalReason} There is no usable X11 fallback either: {x11Reason}";
    }
}
