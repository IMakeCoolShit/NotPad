using NotPad.Core;
using NotPad.Core.Hotkeys;
using NotPad.Core.Hotkeys.Windows;
using Xunit;

namespace NotPad.Tests;

/// <summary>Pins the contract that makes a refused chord a message rather than a failed start.</summary>
/// <remarks>
/// <para>
/// The single most valuable assertion here is that <c>Create()</c> never throws. It runs on the
/// startup path, on machines the developer will never see: a Wayland laptop, a headless CI
/// container, a Linux box with no <c>libX11</c>, a second copy of the application launched while
/// the first already owns both chords. If it threw on any of those, the application would refuse
/// to start over a convenience feature.
/// </para>
/// <para>
/// The real <c>RegisterHotKey</c> and <c>XGrabKey</c> paths are not exercised here — they need a
/// live desktop and a window handle, and a test that took two chords away from the machine running
/// it would be a hostile thing to put in a suite. What is covered is the decoding of
/// <c>WM_HOTKEY</c>, which is the one piece of the Windows backend that is pure logic and the one
/// place a wrong comparison would route a screenshot to the recorder.
/// </para>
/// </remarks>
public sealed class GlobalHotkeyBackendFactoryTests
{
    private readonly GlobalHotkeyBackendFactory _factory = new(NullLogSink.Instance);

    [Fact]
    public void Create_NeverThrows()
    {
        using var backend = _factory.Create();

        Assert.NotNull(backend);
    }

    [Fact]
    public void Create_CalledRepeatedly_ReturnsIndependentInstances()
    {
        using var first = _factory.Create();
        using var second = _factory.Create();

        Assert.NotSame(first, second);
    }

    [Fact]
    public void Create_SupportedAndReason_AreAlwaysConsistent()
    {
        using var backend = _factory.Create();

        if (backend.IsSupported)
        {
            Assert.Null(backend.UnsupportedReason);
        }
        else
        {
            Assert.False(
                string.IsNullOrWhiteSpace(backend.UnsupportedReason),
                "an unsupported backend must carry a sentence the status strip can show");
        }
    }

    [Fact]
    public void Create_OnWindows_ReportsSupported()
    {
        using var backend = _factory.Create();

        if (OperatingSystem.IsWindows())
        {
            Assert.True(backend.IsSupported, "RegisterHotKey is always available on Windows");
        }
        else if (!OperatingSystem.IsLinux())
        {
            Assert.False(backend.IsSupported, "there is no hotkey backend outside Windows and Linux");
        }
    }

    [Fact]
    public void Create_DisposedTwice_IsSafe()
    {
        var backend = _factory.Create();

        backend.Dispose();
        backend.Dispose();
    }

    [Fact]
    public void UnsupportedBackend_RefusesRegistrationAndCarriesTheReason()
    {
        using UnsupportedGlobalHotkeys backend = new("no X server here");

        var registration = backend.Register(0, [GlobalHotkey.QuickCapture]);

        Assert.False(registration.IsRegistered);
        Assert.Equal("no X server here", registration.Reason);
        Assert.Equal("no X server here", backend.UnsupportedReason);
        Assert.False(backend.IsSupported);
    }

    [Fact]
    public void UnsupportedBackend_IgnoresEveryNativeMessageAndSurvivesSubscription()
    {
        using UnsupportedGlobalHotkeys backend = new("headless");

        // The event is declared with empty accessors precisely so that never raising it is not a
        // CS0067 warning, which is a build error here. Subscribing must still be harmless.
        void OnPressed(object? sender, GlobalHotkey hotkey) => Assert.Fail("the unsupported backend never raises Pressed");

        backend.Pressed += OnPressed;

        Assert.False(backend.TryHandleNativeMessage(0, 0));

        if (OperatingSystem.IsWindows())
        {
            // Reading the constant is what needs the guard, not the call: NativeMethodsWin32 is
            // attributed for Windows and CA1416 is a build error here.
            Assert.False(backend.TryHandleNativeMessage(NativeMethodsWin32.WM_HOTKEY, (nint)GlobalHotkey.Screenshot));
        }

        backend.Pressed -= OnPressed;
    }

    [Fact]
    public void RegistrationComplete_IsRegisteredWithNothingToReport()
    {
        Assert.True(GlobalHotkeyRegistration.Complete.IsRegistered);
        Assert.Null(GlobalHotkeyRegistration.Complete.Reason);
    }

    [Fact]
    public void Describe_IsTotalOverTheEnumAndNeverEmpty()
    {
        foreach (var hotkey in Enum.GetValues<GlobalHotkey>())
        {
            Assert.False(string.IsNullOrWhiteSpace(GlobalHotkeyChords.Describe(hotkey)));
            Assert.False(string.IsNullOrWhiteSpace(GlobalHotkeyChords.DescribeAction(hotkey)));
        }
    }

    [Fact]
    public void Describe_UsesTheOneSpellingOfEachChord()
    {
        Assert.Equal(AppConstants.SHORTCUT_SCREENSHOT, GlobalHotkeyChords.Describe(GlobalHotkey.Screenshot));
        Assert.Equal(AppConstants.SHORTCUT_TOGGLE_RECORDING, GlobalHotkeyChords.Describe(GlobalHotkey.ToggleRecording));
        Assert.Equal(AppConstants.SHORTCUT_QUICK_CAPTURE, GlobalHotkeyChords.Describe(GlobalHotkey.QuickCapture));
    }

    [Fact]
    public void NeedsScreenCapture_IsFalseOnlyForQuickCapture()
    {
        Assert.True(GlobalHotkeyChords.NeedsScreenCapture(GlobalHotkey.Screenshot));
        Assert.True(GlobalHotkeyChords.NeedsScreenCapture(GlobalHotkey.ToggleRecording));
        Assert.False(GlobalHotkeyChords.NeedsScreenCapture(GlobalHotkey.QuickCapture));
    }

    [Fact]
    public void Describe_SurvivesAValueOutsideTheEnum()
    {
        // Casting an unknown int is what a corrupt WM_HOTKEY wParam would produce. A message
        // formatter is not a place to throw.
        Assert.False(string.IsNullOrWhiteSpace(GlobalHotkeyChords.Describe((GlobalHotkey)99)));
        Assert.False(string.IsNullOrWhiteSpace(GlobalHotkeyChords.DescribeAction((GlobalHotkey)99)));
    }

    [Fact]
    public void All_ContainsEveryHotkeyExactlyOnce()
    {
        var all = GlobalHotkeyChords.All.ToArray();

        Assert.Equal(Enum.GetValues<GlobalHotkey>().Length, all.Length);
        Assert.Equal(all.Length, all.Distinct().Count());
        Assert.Contains(GlobalHotkey.Screenshot, all);
        Assert.Contains(GlobalHotkey.ToggleRecording, all);
        Assert.Contains(GlobalHotkey.QuickCapture, all);
    }

    [Fact]
    public void HotkeyIds_AreTheWindowsIdsAndNoneIsZero()
    {
        // The enum ordinal is the RegisterHotKey id and the WM_HOTKEY wParam. Zero is skipped so
        // that an uninitialised id is not a valid one.
        Assert.Equal(1, (int)GlobalHotkey.Screenshot);
        Assert.Equal(2, (int)GlobalHotkey.ToggleRecording);
        Assert.Equal(3, (int)GlobalHotkey.QuickCapture);

        foreach (var hotkey in Enum.GetValues<GlobalHotkey>())
        {
            Assert.NotEqual(0, (int)hotkey);
        }
    }

    [Fact]
    public void WindowsBackend_RaisesPressedForEachRegisteredHotkeyId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using WindowsGlobalHotkeys backend = new(NullLogSink.Instance);

        List<GlobalHotkey> raised = [];
        backend.Pressed += (_, hotkey) => raised.Add(hotkey);

        Assert.True(backend.TryHandleNativeMessage(NativeMethodsWin32.WM_HOTKEY, (nint)GlobalHotkey.Screenshot));
        Assert.True(backend.TryHandleNativeMessage(NativeMethodsWin32.WM_HOTKEY, (nint)GlobalHotkey.ToggleRecording));
        Assert.True(backend.TryHandleNativeMessage(NativeMethodsWin32.WM_HOTKEY, (nint)GlobalHotkey.QuickCapture));

        Assert.Equal(
            [GlobalHotkey.Screenshot, GlobalHotkey.ToggleRecording, GlobalHotkey.QuickCapture],
            raised);
    }

    [Theory]
    [InlineData(0x0100u)]
    [InlineData(0x0101u)]
    [InlineData(0x0010u)]
    public void WindowsBackend_IgnoresEveryMessageThatIsNotWmHotkey(uint message)
    {
        // WM_KEYDOWN, WM_KEYUP and WM_CLOSE. The hook sees every message the shell window gets, so
        // a comparison that was too loose would claim ordinary typing and swallow it.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using WindowsGlobalHotkeys backend = new(NullLogSink.Instance);

        backend.Pressed += (_, _) => Assert.Fail("only WM_HOTKEY may raise Pressed");

        Assert.False(backend.TryHandleNativeMessage(message, 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(-1)]
    [InlineData(99)]
    public void WindowsBackend_IgnoresAHotkeyIdItDidNotRegister(int id)
    {
        // Claiming a WM_HOTKEY that belongs to something else would swallow it, so an unknown id
        // returns false and the message goes on to the default window procedure.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using WindowsGlobalHotkeys backend = new(NullLogSink.Instance);

        backend.Pressed += (_, _) => Assert.Fail("an id outside the enum is not this backend's hotkey");

        Assert.False(backend.TryHandleNativeMessage(NativeMethodsWin32.WM_HOTKEY, id));
    }

    [Fact]
    public void WindowsBackend_ReportsSupportedWithNoReason()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using WindowsGlobalHotkeys backend = new(NullLogSink.Instance);

        Assert.True(backend.IsSupported);
        Assert.Null(backend.UnsupportedReason);
    }

    [Fact]
    public void WindowsBackend_DisposedWithoutRegistering_IsSafeAndIdempotent()
    {
        // The corrupt-database path closes the shell before Attach is ever reached, so a backend
        // that never registered is disposed exactly like one that did.
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WindowsGlobalHotkeys backend = new(NullLogSink.Instance);

        backend.Dispose();
        backend.Dispose();
    }

    [Fact]
    public void WindowsBackend_AfterDispose_StopsClaimingMessages()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WindowsGlobalHotkeys backend = new(NullLogSink.Instance);
        backend.Pressed += (_, _) => Assert.Fail("a hotkey that arrives after disposal must not start a capture");

        backend.Dispose();

        // A WM_HOTKEY already in the queue when UnregisterHotKey ran is still dispatched afterwards,
        // and by then the shell is closing.
        Assert.False(backend.TryHandleNativeMessage(NativeMethodsWin32.WM_HOTKEY, (nint)GlobalHotkey.Screenshot));
    }
}
