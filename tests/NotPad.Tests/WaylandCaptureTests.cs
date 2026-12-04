using NotPad.Core;
using NotPad.Core.Capture;
using NotPad.Core.Capture.Linux;
using Tmds.DBus.Protocol;
using Xunit;

namespace NotPad.Tests;

/// <summary>The parts of the Wayland capture path that can be checked without a compositor.</summary>
/// <remarks>
/// <para>
/// <b>What is deliberately not here.</b> The portal handshake, the PipeWire pipeline and the
/// screen cast itself need a running Wayland session, a session bus, two portal services and
/// PipeWire. No unit test can stand those up, and one that mocked them would be testing the mock.
/// They are exercised instead by <c>--capture-selftest</c> against a headless compositor in a
/// container.
/// </para>
/// <para>
/// <b>What is here is everything with a decision in it.</b> The request-path arithmetic decides
/// whether a portal reply is ever heard at all; the support description decides what the user is
/// told and whether a working feature is disabled; the region scaling decides which pixels a
/// per-monitor screenshot keeps; the tool search decides which program is run. Each of those was
/// a real defect risk and each is a pure function.
/// </para>
/// </remarks>
public sealed class WaylandCaptureTests
{
    private static readonly ScreenshotTool _grim = ScreenshotTools.All[0];

    [Theory]
    [InlineData(":1.42", "1_42")]
    [InlineData(":1.0", "1_0")]
    [InlineData(":1.1234.5", "1_1234_5")]
    [InlineData("org.example.Thing", "org_example_Thing")]
    public void BuildSenderKey_StripsTheColonAndReplacesDots(string uniqueName, string expected)
    {
        Assert.Equal(expected, XdgPortalClient.BuildSenderKey(uniqueName));
    }

    [Fact]
    public void BuildRequestPath_MatchesWhatThePortalWillUse()
    {
        // If this is ever wrong the subscription listens to a path nothing is sent to, and every
        // portal call times out while the portal is answering immediately.
        Assert.Equal(
            "/org/freedesktop/portal/desktop/request/1_42/notpad_7",
            XdgPortalClient.BuildRequestPath("1_42", "notpad_7"));
    }

    [Fact]
    public void BuildRequestPath_UsesTheDocumentedPrefix()
    {
        Assert.StartsWith(
            PortalNames.REQUEST_PATH_PREFIX,
            XdgPortalClient.BuildRequestPath("1_1", "token"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeUnsupported_WithAPortal_IsSupportedForBothIntents()
    {
        Assert.Null(WaylandCaptureSupport.DescribeUnsupported(true, null, CaptureIntent.Screenshot, null));
        Assert.Null(WaylandCaptureSupport.DescribeUnsupported(true, null, CaptureIntent.Recording, null));
    }

    [Fact]
    public void DescribeUnsupported_NoPortalButAToolIsInstalled_AllowsScreenshotsAndRefusesRecording()
    {
        // The case that matters: a bare wlroots session with grim and no portal takes perfectly
        // good screenshots. Disabling them because a D-Bus service is missing would remove a
        // feature that works.
        Assert.Null(
            WaylandCaptureSupport.DescribeUnsupported(false, "no portal here", CaptureIntent.Screenshot, "grim"));

        var recording = WaylandCaptureSupport.DescribeUnsupported(
            false, "no portal here", CaptureIntent.Recording, "grim");

        Assert.NotNull(recording);
        Assert.Contains("no portal here", recording, StringComparison.Ordinal);
        Assert.Contains("Recording", recording, StringComparison.Ordinal);
    }

    [Fact]
    public void DescribeUnsupported_NothingAtAll_NamesWhatToInstall()
    {
        var reason = WaylandCaptureSupport.DescribeUnsupported(
            false, "no portal here", CaptureIntent.Screenshot, null);

        Assert.NotNull(reason);

        foreach (var tool in ScreenshotTools.All)
        {
            Assert.Contains(tool.FileName, reason, StringComparison.Ordinal);
            Assert.Contains(tool.PackageName, reason, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DescribeUnsupported_WithNoPortalReason_StillProducesASentence()
    {
        var reason = WaylandCaptureSupport.DescribeUnsupported(false, null, CaptureIntent.Recording, null);

        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    [Fact]
    public void ScaleRegionToImage_SameUnits_CropsExactly()
    {
        var crop = WaylandCaptureSupport.ScaleRegionToImage(
            new CaptureRegion(1920, 0, 1920, 1080),
            new CaptureRegion(0, 0, 3840, 1080),
            3840,
            1080);

        Assert.Equal(new CaptureRegion(1920, 0, 1920, 1080), crop);
    }

    [Fact]
    public void ScaleRegionToImage_DoubledDevicePixels_ScalesTheRectangle()
    {
        // A 200% monitor: the layout is 1280x720 and the portal's image is 2560x1440. Cropping the
        // layout rectangle unscaled would return the top-left quarter of the wrong screen.
        var crop = WaylandCaptureSupport.ScaleRegionToImage(
            new CaptureRegion(1280, 0, 1280, 720),
            new CaptureRegion(0, 0, 2560, 720),
            5120,
            1440);

        Assert.Equal(new CaptureRegion(2560, 0, 2560, 1440), crop);
    }

    [Fact]
    public void ScaleRegionToImage_NegativeOrigin_IsRebasedOntoTheImage()
    {
        // A monitor to the left of the primary one starts at a negative virtual-screen X. Clamping
        // that to zero silently captures the wrong screen.
        var crop = WaylandCaptureSupport.ScaleRegionToImage(
            new CaptureRegion(-1920, 0, 1920, 1080),
            new CaptureRegion(-1920, 0, 3840, 1080),
            3840,
            1080);

        Assert.Equal(new CaptureRegion(0, 0, 1920, 1080), crop);
    }

    [Fact]
    public void ScaleRegionToImage_RegionOutsideTheImage_IsEmptySoTheCallerTakesEverything()
    {
        // A monitor the portal's screenshot did not include: the layout says it is there, the
        // image stops before it.
        var crop = WaylandCaptureSupport.ScaleRegionToImage(
            new CaptureRegion(4000, 0, 1920, 1080),
            new CaptureRegion(0, 0, 1920, 1080),
            1920,
            1080);

        Assert.True(crop.IsEmpty);
    }

    [Theory]
    [InlineData(0, 0, 0, 0)]
    [InlineData(1920, 1080, 0, 1080)]
    [InlineData(1920, 1080, 1920, 0)]
    public void ScaleRegionToImage_ImpossibleInputs_AreEmpty(
        int regionWidth, int regionHeight, int imageWidth, int imageHeight)
    {
        var crop = WaylandCaptureSupport.ScaleRegionToImage(
            new CaptureRegion(0, 0, regionWidth, regionHeight),
            new CaptureRegion(0, 0, 1920, 1080),
            imageWidth,
            imageHeight);

        Assert.True(crop.IsEmpty);
    }

    [Fact]
    public void ScaleRegionToImage_UnknownVirtualBounds_FallsBackToPlainClipping()
    {
        var crop = WaylandCaptureSupport.ScaleRegionToImage(
            new CaptureRegion(10, 10, 4000, 4000),
            CaptureRegion.Empty,
            1920,
            1080);

        Assert.Equal(new CaptureRegion(10, 10, 1910, 1070), crop);
    }

    [Fact]
    public void ScreenCastCrop_DrawnRegion_IsCutOutAtItsOwnPositionAndSize()
    {
        // The recording used to scale the whole stream down to the region's size, so a drawn
        // rectangle recorded the full screen squashed into it and ignored where it was drawn.
        var crop = WaylandCaptureSupport.ScreenCastCrop(
            new CaptureRegion(-1500, 200, 640, 480),
            new CaptureRegion(-1920, 0, 3840, 1080));

        Assert.Equal(new CaptureRegion(420, 200, 640, 480), crop);
    }

    [Fact]
    public void ScreenCastCrop_EmptyRegion_KeepsTheWholeFrame()
    {
        var crop = WaylandCaptureSupport.ScreenCastCrop(CaptureRegion.Empty, new CaptureRegion(0, 0, 1920, 1080));

        Assert.Equal(new CaptureRegion(0, 0, 1920, 1080), crop);
    }

    [Fact]
    public void CopyCrop_CopiesOnlyTheCroppedPixelsRowByRow()
    {
        // A 4x3 image where every pixel's bytes hold its own index, copied into a padded destination.
        const int imageWidth = 4;
        const int imageHeight = 3;
        const int destinationStride = 3 * CapturedFrame.BYTES_PER_PIXEL;
        var source = new byte[imageWidth * imageHeight * CapturedFrame.BYTES_PER_PIXEL];
        for (var index = 0; index < source.Length; index++)
        {
            source[index] = (byte)(index / CapturedFrame.BYTES_PER_PIXEL);
        }

        var destination = new byte[2 * destinationStride];

        WaylandCaptureSupport.CopyCrop(
            source, imageWidth * CapturedFrame.BYTES_PER_PIXEL, new CaptureRegion(1, 1, 2, 2), destination, destinationStride);

        byte[] expected =
        [
            5, 5, 5, 5, 6, 6, 6, 6, 0, 0, 0, 0,
            9, 9, 9, 9, 10, 10, 10, 10, 0, 0, 0, 0
        ];
        Assert.Equal(expected, destination);
    }

    [Fact]
    public void FindExecutable_ReturnsTheFirstDirectoryOnThePathThatHasIt()
    {
        var found = ScreenshotTools.FindExecutable(
            "grim", "/usr/local/bin:/usr/bin:/bin", path => path == "/usr/bin/grim" || path == "/bin/grim");

        Assert.Equal("/usr/bin/grim", found);
    }

    [Fact]
    public void FindExecutable_SkipsEmptyPathEntriesRatherThanSearchingTheCurrentDirectory()
    {
        // An empty PATH element means "the current directory" in the POSIX rules. Resolving a
        // screenshot tool out of whatever folder the app was started from runs something the user
        // did not install.
        var found = ScreenshotTools.FindExecutable("grim", "::/usr/bin", path => path.EndsWith("grim", StringComparison.Ordinal));

        Assert.Equal("/usr/bin/grim", found);
    }

    [Fact]
    public void FindExecutable_HandlesATrailingSlashWithoutDoublingIt()
    {
        var found = ScreenshotTools.FindExecutable("grim", "/usr/bin/", path => path == "/usr/bin/grim");

        Assert.Equal("/usr/bin/grim", found);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void FindExecutable_WithNoPath_FindsNothing(string? pathVariable)
    {
        Assert.Null(ScreenshotTools.FindExecutable("grim", pathVariable, _ => true));
    }

    [Fact]
    public void FindFirstAvailable_PrefersGrimOverTheDesktopSpecificTools()
    {
        var found = ScreenshotTools.FindFirstAvailable("/usr/bin", _ => true);

        Assert.NotNull(found);
        Assert.Equal(_grim.FileName, found.Value.Tool.FileName);
    }

    [Fact]
    public void FindFirstAvailable_FallsThroughToTheNextToolWhenTheFirstIsMissing()
    {
        var found = ScreenshotTools.FindFirstAvailable(
            "/usr/bin", path => path.EndsWith("gnome-screenshot", StringComparison.Ordinal));

        Assert.NotNull(found);
        Assert.Equal("gnome-screenshot", found.Value.Tool.FileName);
        Assert.Equal("/usr/bin/gnome-screenshot", found.Value.ExecutablePath);
    }

    [Fact]
    public void FindFirstAvailable_WithNothingInstalled_ReturnsNull()
    {
        Assert.Null(ScreenshotTools.FindFirstAvailable("/usr/bin:/bin", _ => false));
    }

    [Fact]
    public void EveryScreenshotTool_TakesTheOutputPathLast()
    {
        // The whole table depends on this: the output path is appended rather than substituted, so
        // a path containing a space needs no escaping.
        foreach (var tool in ScreenshotTools.All)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.FileName));
            Assert.False(string.IsNullOrWhiteSpace(tool.PackageName));
            Assert.DoesNotContain(tool.LeadingArguments, argument => argument.Contains("{0}", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ResolveFileUri_UnescapesThePathThePortalWrote()
    {
        Assert.Equal(
            "/home/dev/My Pictures/shot.png",
            PortalValues.ResolveFileUri("file:///home/dev/My%20Pictures/shot.png"));
    }

    [Fact]
    public void ResolveFileUri_AcceptsADocumentPortalPath()
    {
        Assert.Equal(
            "/run/user/1000/doc/1a2b3c/screenshot.png",
            PortalValues.ResolveFileUri("file:///run/user/1000/doc/1a2b3c/screenshot.png"));
    }

    [Theory]
    [InlineData("http://example.com/shot.png")]
    [InlineData("/tmp/shot.png")]
    [InlineData("")]
    public void ResolveFileUri_AnythingThatIsNotALocalFile_Throws(string uri)
    {
        Assert.Throws<ScreenCaptureException>(() => PortalValues.ResolveFileUri(uri));
    }

    [Fact]
    public void Unwrap_PeelsNestedVariants()
    {
        var nested = VariantValue.Variant(VariantValue.Variant(VariantValue.String("inner")));

        Assert.Equal("inner", PortalValues.Unwrap(nested).GetString());
    }

    [Fact]
    public void TryGetString_ReadsAVariantWrappedString()
    {
        Dictionary<string, VariantValue> results = new(StringComparer.Ordinal)
        {
            [PortalNames.URI_RESULT] = VariantValue.Variant(VariantValue.String("file:///tmp/a.png"))
        };

        Assert.Equal("file:///tmp/a.png", PortalValues.TryGetString(results, PortalNames.URI_RESULT));
    }

    [Fact]
    public void TryGetString_MissingOrWronglyTypedKey_IsNull()
    {
        Dictionary<string, VariantValue> results = new(StringComparer.Ordinal)
        {
            ["number"] = VariantValue.UInt32(7)
        };

        Assert.Null(PortalValues.TryGetString(results, "absent"));
        Assert.Null(PortalValues.TryGetString(results, "number"));
    }

    [Fact]
    public void TryGetIntPair_ReadsTheStreamSizeTheScreenCastPortalSends()
    {
        Dictionary<string, VariantValue> properties = new(StringComparer.Ordinal)
        {
            [PortalNames.SIZE_STREAM_PROPERTY] =
                VariantValue.Variant(VariantValue.Struct(VariantValue.Int32(2560), VariantValue.Int32(1440)))
        };

        Assert.Equal((2560, 1440), PortalValues.TryGetIntPair(properties, PortalNames.SIZE_STREAM_PROPERTY));
    }

    [Fact]
    public void TryGetIntPair_AShapeThePortalDidNotSend_IsNullRatherThanAnException()
    {
        // A backend that omits the size, or sends it as something else, must degrade to "use the
        // whole screen" rather than fail the recording with a D-Bus type name in the message.
        Dictionary<string, VariantValue> properties = new(StringComparer.Ordinal)
        {
            ["wrong-arity"] = VariantValue.Struct(VariantValue.Int32(1)),
            ["wrong-type"] = VariantValue.Struct(VariantValue.String("a"), VariantValue.String("b")),
            ["not-a-struct"] = VariantValue.UInt32(3)
        };

        Assert.Null(PortalValues.TryGetIntPair(properties, "absent"));
        Assert.Null(PortalValues.TryGetIntPair(properties, "wrong-arity"));
        Assert.Null(PortalValues.TryGetIntPair(properties, "wrong-type"));
        Assert.Null(PortalValues.TryGetIntPair(properties, "not-a-struct"));
    }

    [Fact]
    public void PortalResponse_DistinguishesSuccessFromCancellation()
    {
        PortalResponse success = new(PortalNames.RESPONSE_SUCCESS, []);
        PortalResponse cancelled = new(PortalNames.RESPONSE_CANCELLED, []);
        PortalResponse ended = new(PortalNames.RESPONSE_ENDED, []);

        Assert.True(success.IsSuccess);
        Assert.False(success.WasCancelled);

        Assert.False(cancelled.IsSuccess);
        Assert.True(cancelled.WasCancelled);

        Assert.False(ended.IsSuccess);
        Assert.False(ended.WasCancelled);
    }

    [Fact]
    public void PortalResponse_TryGetResult_IsNullForAKeyThePortalDidNotSend()
    {
        PortalResponse response = new(PortalNames.RESPONSE_SUCCESS, []);

        Assert.Null(response.TryGetResult(PortalNames.RESTORE_TOKEN_RESULT));
    }

    [Fact]
    public void CancelledCapture_IsAScreenCaptureExceptionButNotAnUnsupportedOne()
    {
        // The retry logic branches on this: a user who pressed Cancel must not be shown the same
        // dialog again, while a stale restore token must be retried without one.
        var cancelled = new ScreenCaptureCancelledException("the user said no");

        Assert.IsAssignableFrom<ScreenCaptureException>(cancelled);
        Assert.IsNotType<ScreenCaptureUnsupportedException>(cancelled);
    }

    [Fact]
    public void NullScreenCastTokenStore_RemembersNothingAndNeverThrows()
    {
        var store = NullScreenCastTokenStore.Instance;

        store.Write("a-token");

        Assert.Null(store.Read());
    }

    [Fact]
    public void ScreenCastRestoreTokenKey_IsDistinctFromEveryOtherMetadataKey()
    {
        string[] keys =
        [
            AppConstants.META_KEY_ACTIVE_NOTE_ID,
            AppConstants.META_KEY_MAIN_WINDOW_BOUNDS,
            AppConstants.META_KEY_VIEWER_WINDOW_BOUNDS,
            AppConstants.META_KEY_SIDE_PANEL_WIDTH,
            AppConstants.META_KEY_SIDE_PANEL_VISIBLE,
            AppConstants.META_KEY_EDITOR_FONT_SIZE,
            AppConstants.META_KEY_CAPTURE_OPTIONS,
            AppConstants.META_KEY_XWAYLAND_BANNER_DISMISSED,
            AppConstants.META_KEY_SCREENCAST_RESTORE_TOKEN
        ];

        Assert.Equal(keys.Length, keys.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void PortalNames_AreSpeltExactlyAsTheSpecificationDefinesThem()
    {
        // D-Bus has no compiler: a typo here is an UnknownMethod error at the moment the user
        // presses the screenshot key, on a desktop the developer does not have.
        Assert.Equal("org.freedesktop.portal.Desktop", PortalNames.DESKTOP_BUS_NAME);
        Assert.Equal("/org/freedesktop/portal/desktop", PortalNames.DESKTOP_OBJECT_PATH);
        Assert.Equal("org.freedesktop.portal.Request", PortalNames.REQUEST_INTERFACE);
        Assert.Equal("org.freedesktop.portal.Session", PortalNames.SESSION_INTERFACE);
        Assert.Equal("org.freedesktop.portal.Screenshot", PortalNames.SCREENSHOT_INTERFACE);
        Assert.Equal("org.freedesktop.portal.ScreenCast", PortalNames.SCREEN_CAST_INTERFACE);
        Assert.Equal("org.freedesktop.portal.GlobalShortcuts", PortalNames.GLOBAL_SHORTCUTS_INTERFACE);
        Assert.Equal(0u, PortalNames.RESPONSE_SUCCESS);
        Assert.Equal(1u, PortalNames.RESPONSE_CANCELLED);
        Assert.Equal(2u, PortalNames.RESPONSE_ENDED);
        Assert.Equal(1u, PortalNames.SOURCE_TYPE_MONITOR);
        Assert.Equal(2u, PortalNames.CURSOR_MODE_EMBEDDED);
        Assert.Equal(2u, PortalNames.PERSIST_MODE_PERSISTENT);
    }
}
