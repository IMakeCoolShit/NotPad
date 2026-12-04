namespace NotPad.Core.Capture.Linux;

/// <summary>What a Wayland session can capture, and how a screen rectangle maps onto a screenshot.</summary>
/// <remarks>
/// Pure functions over plain values, so the unavailable-capture message and the per-monitor crop are
/// testable without a compositor. No platform attribute: it calls nothing, and <c>CA1416</c> would fire on
/// its tests on the Windows build.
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
    /// Recording and screenshots differ: with no portal but <c>grim</c> installed, screenshots work and
    /// recording does not, so one "unavailable" flag would disable a working feature.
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
    /// XWayland reports layout in logical pixels while a portal screenshot is in device pixels, so the
    /// rectangle must be scaled before cropping. A rectangle outside the image yields
    /// <see cref="CaptureRegion.Empty"/>, which the caller treats as "use the whole image".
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

    /// <summary>The part of a screen-cast frame a recording keeps, when the stream is scaled to the layout's size.</summary>
    /// <remarks>
    /// The region is in the layout's coordinates, so at the layout's size the crop is the region itself and
    /// every frame matches the size the <c>.nxrec</c> header declared. An empty region, or one outside the
    /// layout, keeps the whole frame, as a screenshot does.
    /// </remarks>
    internal static CaptureRegion ScreenCastCrop(CaptureRegion region, CaptureRegion layout)
    {
        var crop = ScaleRegionToImage(region, layout, layout.Width, layout.Height);

        return crop.IsEmpty ? new CaptureRegion(0, 0, layout.Width, layout.Height) : crop;
    }

    /// <summary>Copies the <paramref name="crop"/> rectangle of a BGRA image into a BGRA destination, row by row.</summary>
    internal static void CopyCrop(
        ReadOnlySpan<byte> source, int sourceStride, CaptureRegion crop, Span<byte> destination, int destinationStride)
    {
        var rowBytes = crop.Width * CapturedFrame.BYTES_PER_PIXEL;

        for (var row = 0; row < crop.Height; row++)
        {
            var sourceOffset = ((crop.Y + row) * sourceStride) + (crop.X * CapturedFrame.BYTES_PER_PIXEL);

            source.Slice(sourceOffset, rowBytes).CopyTo(destination.Slice(row * destinationStride, rowBytes));
        }
    }
}
