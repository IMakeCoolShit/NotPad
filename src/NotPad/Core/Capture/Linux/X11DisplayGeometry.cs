using System.Globalization;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Linux;

/// <summary>Monitor layout as an open X11 connection reports it.</summary>
/// <remarks>
/// <para>
/// <b>Two backends need this and only one of them captures through X11.</b> The X11 backend uses
/// it for the obvious reason. The Wayland portal backend uses it because a Wayland session with
/// XWayland running — which is every GNOME, KDE, Sway and Hyprland session as shipped — exposes
/// the compositor's real monitor layout through XWayland's Xinerama, and the portal offers no
/// equivalent without first opening a screen cast and asking the user for permission. Reading the
/// geometry from XWayland and the pixels from the portal is what lets the Capture menu offer a
/// per-monitor choice on Wayland at all.
/// </para>
/// <para>
/// <b>Geometry is not pixels.</b> Nothing here reads image data, so the fact that XWayland cannot
/// see native Wayland windows — the whole reason the portal backend exists — does not apply: the
/// monitor rectangles it reports are the compositor's own.
/// </para>
/// <para>
/// Xinerama is loaded opportunistically and is deliberately not a package dependency. Without it
/// there is one screen covering the whole desktop, which is what X really presents without it.
/// </para>
/// </remarks>
[SupportedOSPlatform("linux")]
internal static class X11DisplayGeometry
{
    /// <summary>The bounding box of every monitor on <paramref name="display"/>.</summary>
    internal static CaptureRegion GetVirtualScreenBounds(nint display)
    {
        var screen = NativeMethodsX11.XDefaultScreen(display);

        return new CaptureRegion(
            0,
            0,
            NativeMethodsX11.XDisplayWidth(display, screen),
            NativeMethodsX11.XDisplayHeight(display, screen));
    }

    /// <summary>The monitors, or one screen covering everything when Xinerama says nothing.</summary>
    internal static IReadOnlyList<CaptureDisplay> Describe(nint display)
    {
        var monitors = QueryXinerama(display);

        if (monitors.Count > 0)
        {
            return monitors;
        }

        // No Xinerama, or it reported nothing useful. One screen covering everything is a correct
        // answer rather than a fallback: without Xinerama, X really does present one screen.
        var bounds = GetVirtualScreenBounds(display);

        return [BuildDisplay("0", index: 0, bounds, isPrimary: true)];
    }

    /// <summary>The Xinerama screens, or an empty list when the extension is absent or inactive.</summary>
    private static unsafe List<CaptureDisplay> QueryXinerama(nint display)
    {
        List<CaptureDisplay> displays = [];

        nint screensPointer = 0;

        try
        {
            if (NativeMethodsX11.XineramaIsActive(display) == 0)
            {
                return displays;
            }

            screensPointer = NativeMethodsX11.XineramaQueryScreens(display, out var screenCount);
            if (screensPointer == 0 || screenCount <= 0)
            {
                return displays;
            }

            var screens = (XineramaScreenInfo*)screensPointer;

            for (var index = 0; index < screenCount; index++)
            {
                var screen = screens[index];

                displays.Add(BuildDisplay(
                    screen.screen_number.ToString(CultureInfo.InvariantCulture),
                    index,
                    new CaptureRegion(screen.x_org, screen.y_org, screen.width, screen.height),
                    isPrimary: index == 0));
            }

            return displays;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // libXinerama is deliberately not a package dependency. Without it there is one screen
            // covering the whole desktop, which the caller falls back to.
            return [];
        }
        finally
        {
            if (screensPointer != 0)
            {
                NativeMethodsX11.XFree(screensPointer);
            }
        }
    }

    private static CaptureDisplay BuildDisplay(string id, int index, CaptureRegion bounds, bool isPrimary) =>
        new(
            id,
            $"Display {(index + 1).ToString(CultureInfo.InvariantCulture)} "
            + $"({bounds.Width.ToString(CultureInfo.InvariantCulture)}x{bounds.Height.ToString(CultureInfo.InvariantCulture)})",
            bounds,
            isPrimary);
}
