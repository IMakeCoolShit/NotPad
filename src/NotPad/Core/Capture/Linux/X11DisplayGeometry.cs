using System.Globalization;
using System.Runtime.Versioning;

namespace NotPad.Core.Capture.Linux;

/// <summary>Monitor layout as an open X11 connection reports it.</summary>
/// <remarks>
/// Also used by the Wayland portal backend: XWayland's Xinerama exposes the compositor's real monitor
/// layout, and the portal offers none without opening a screen cast. Rectangles are not pixels, so
/// XWayland's blindness to Wayland windows does not matter here. Xinerama is optional; without it there is
/// one screen covering the desktop.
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
