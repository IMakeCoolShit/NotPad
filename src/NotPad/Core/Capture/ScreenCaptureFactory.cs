using System.Runtime.Versioning;
using NotPad.Core.Capture.Linux;
using NotPad.Core.Capture.Windows;
using NotPad.Core.Imaging;

namespace NotPad.Core.Capture;

/// <summary>Picks the capture backend for the running platform and session. Never throws.</summary>
/// <remarks>
/// <para>
/// The connection is probed in <see cref="Create"/>, on the caller's (owning) thread, so the Capture menu
/// can disable itself with a reason up front. On Linux the Wayland portal backend is preferred whenever
/// <c>$WAYLAND_DISPLAY</c> is set, because X11 capture shows native Wayland windows as black; X11 is the
/// fallback for pure X11 sessions and portal-less Wayland ones.
/// </para>
/// <para>
/// Every failure becomes an <see cref="UnsupportedScreenCapture"/> carrying a reason, never an exception,
/// so menu builds need no try/catch.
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
    /// On a Wayland session the portal is the thing to fix, so it leads; reporting only the X11
    /// failure would send people looking for an X server they do not need.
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
