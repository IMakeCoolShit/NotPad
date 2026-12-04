using System.Runtime.Versioning;
using NotPad.Core;
using NotPad.Core.Hotkeys;
using NotPad.Core.Hotkeys.Linux;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The X11 backend against a real X server: CI's Linux job runs the suite under <c>xvfb-run</c>. Each backend
/// opens its own display connection, so a second one stands in for another application owning a chord.
/// Elsewhere (Windows, or Linux without a display) there is nothing to grab and the tests return early.
/// </summary>
public sealed class X11GlobalHotkeysLiveTests
{
    [SupportedOSPlatformGuard("linux")]
    private static bool HasXServer =>
        OperatingSystem.IsLinux() && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"));

    [Fact]
    public void Register_OneChordOwnedElsewhere_KeepsTheOthersAndNamesOnlyThatOne()
    {
        if (!HasXServer)
        {
            return;
        }

        using X11GlobalHotkeys otherApplication = new(NullLogSink.Instance);
        Assert.True(otherApplication.Register(0, [GlobalHotkey.Screenshot]).IsRegistered);

        using X11GlobalHotkeys notPad = new(NullLogSink.Instance);
        var registration = notPad.Register(0, [GlobalHotkey.Screenshot, GlobalHotkey.ToggleRecording, GlobalHotkey.QuickCapture]);

        Assert.True(registration.IsRegistered, registration.Reason);
        Assert.Contains(GlobalHotkeyChords.Describe(GlobalHotkey.Screenshot), registration.Reason);
        Assert.DoesNotContain(GlobalHotkeyChords.Describe(GlobalHotkey.ToggleRecording), registration.Reason);
        Assert.DoesNotContain(GlobalHotkeyChords.Describe(GlobalHotkey.QuickCapture), registration.Reason);
    }

    [Fact]
    public void Register_EveryChordOwnedElsewhere_IsRefused()
    {
        if (!HasXServer)
        {
            return;
        }

        using X11GlobalHotkeys otherApplication = new(NullLogSink.Instance);
        Assert.True(otherApplication.Register(0, [GlobalHotkey.QuickCapture]).IsRegistered);

        using X11GlobalHotkeys notPad = new(NullLogSink.Instance);
        var registration = notPad.Register(0, [GlobalHotkey.QuickCapture]);

        Assert.False(registration.IsRegistered);
        Assert.Contains(GlobalHotkeyChords.Describe(GlobalHotkey.QuickCapture), registration.Reason);
    }
}
