namespace NotPad.Core.Capture.Linux;

/// <summary>What a Wayland session can capture, and how a screen rectangle maps onto a screenshot.</summary>
/// <remarks>
/// <para>
/// Pure functions over plain values, so the two decisions that produce user-visible behaviour —
/// the sentence shown when capture is unavailable, and which pixels a per-monitor screenshot
/// keeps — are testable without a compositor, a portal or a D-Bus session. The backend reads the
/// real environment and passes the results in; nothing here touches it.
/// </para>
/// <para>
/// <b>No platform attribute, for the same reason as <see cref="Hotkeys.Linux.LinuxHotkeySupport"/>.</b>
/// It calls nothing, and annotating it would make <c>CA1416</c> — a build error here — fire on
/// every test that exercises it on the Windows build machine.
/// </para>
/// </remarks>
internal static class WaylandCaptureSupport
{
    /// <summary>The reason this Wayland session cannot be captured, or null when it can.</summary>
    /// <param name="portalReason">
    /// Why the XDG portal could not be reached, or null when it was. A null portal reason with no
    /// portal is treated as an unexplained absence rather than a contradiction, because the caller
    /// gets both from separate sources.
    /// </param>
    /// <param name="hasPortal">Whether the desktop portal answered.</param>
    /// <param name="intent">What the backend is about to be used for.</param>
    /// <param name="fallbackToolName">A command-line screenshot tool on the path, or null.</param>
    /// <remarks>
    /// <para>
    /// <b>Recording and screenshots have different answers, which is the whole reason this is a
    /// function rather than a flag.</b> A session with no portal but with <c>grim</c> installed
    /// can take screenshots perfectly well and cannot record at all, because no command-line tool
    /// produces a live stream. Reporting "capture is unavailable" for both would disable a feature
    /// that works.
    /// </para>
    /// </remarks>
    internal static string? DescribeUnsupported(
        bool hasPortal, string? portalReason, CaptureIntent intent, string? fallbackToolName)
    {
        if (hasPortal)
        {
            return null;
        }

        var portalProblem = portalReason ?? "The XDG desktop portal is not available.";

        if (intent == CaptureIntent.Recording)
        {
            return $"{portalProblem} Recording a Wayland session is only possible through it.";
        }

        return fallbackToolName != null
            ? null
            : $"{portalProblem} {ScreenshotTools.DescribeMissingTools()}";
    }

    /// <summary>
    /// Maps a virtual-screen rectangle onto a full-screen image, scaling when the image is not in
    /// the same units as the monitor layout.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The scale factor is the point.</b> XWayland reports the monitor layout in logical
    /// pixels, and a portal screenshot on a display with fractional or integer scaling comes back
    /// in device pixels — a 200% 2560x1440 monitor is 1280x720 of layout and 2560x1440 of image.
    /// Cropping the layout rectangle out of the image without scaling would return the top-left
    /// quarter of the wrong monitor.
    /// </para>
    /// <para>
    /// A rectangle that lands outside the image after scaling produces
    /// <see cref="CaptureRegion.Empty"/>, which the caller reads as "use the whole image". That is
    /// the right answer for a monitor the portal did not include, and a great deal better than a
    /// zero-pixel screenshot.
    /// </para>
    /// </remarks>
    internal static CaptureRegion ScaleRegionToImage(
        CaptureRegion region, CaptureRegion virtualBounds, int imageWidth, int imageHeight)
    {
        if (region.IsEmpty || imageWidth <= 0 || imageHeight <= 0)
        {
            return CaptureRegion.Empty;
        }

        var image = new CaptureRegion(0, 0, imageWidth, imageHeight);

        if (virtualBounds.IsEmpty)
        {
            return region.Intersect(image);
        }

        var horizontalScale = (double)imageWidth / virtualBounds.Width;
        var verticalScale = (double)imageHeight / virtualBounds.Height;

        var left = (int)Math.Round((region.X - virtualBounds.X) * horizontalScale, MidpointRounding.AwayFromZero);
        var top = (int)Math.Round((region.Y - virtualBounds.Y) * verticalScale, MidpointRounding.AwayFromZero);
        var width = (int)Math.Round(region.Width * horizontalScale, MidpointRounding.AwayFromZero);
        var height = (int)Math.Round(region.Height * verticalScale, MidpointRounding.AwayFromZero);

        return new CaptureRegion(left, top, width, height).Intersect(image);
    }
}
