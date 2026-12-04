using NotPad.Core;
using NotPad.Core.Hotkeys;
using NotPad.Core.Hotkeys.Linux;
using Xunit;

namespace NotPad.Tests;

/// <summary>The Linux hotkey arithmetic, tested on whatever machine happens to be building.</summary>
/// <remarks>
/// <para>
/// Both types under test deliberately carry no <c>[SupportedOSPlatform("linux")]</c>, and this is
/// why: they call nothing, so they can be exercised on the Windows build machine, and the mask
/// expansion is the single most worthwhile thing in the Linux path to have a test for. A grab that
/// covers only <c>Control|Shift</c> silently stops working the moment the user's NumLock is on,
/// and nobody testing on a developer machine with the lamp off would ever see it.
/// </para>
/// <para>
/// The <c>LinuxHotkeySupport</c> tests pin the four session shapes. Getting one of them wrong is a
/// Wayland user told their shortcuts work when they do not, or an ordinary X11 user shown a
/// warning about a limitation they do not have.
/// </para>
/// </remarks>
public sealed class X11HotkeyChordsTests
{
    [Fact]
    public void Expand_ProducesEightDistinctMasks()
    {
        var masks = X11HotkeyChords.Expand(X11HotkeyChords.BASE_MODIFIER_MASK);

        Assert.Equal(8, masks.Length);
        Assert.Equal(8, masks.Distinct().Count());
    }

    [Fact]
    public void Expand_IncludesTheBareChord()
    {
        // With no lamp lit the state is exactly the base mask, which is the common case and would
        // be an embarrassing one to miss.
        var masks = X11HotkeyChords.Expand(X11HotkeyChords.BASE_MODIFIER_MASK);

        Assert.Contains(X11HotkeyChords.BASE_MODIFIER_MASK, masks);
    }

    [Fact]
    public void Expand_CoversEverySingleLockModifier()
    {
        var masks = X11HotkeyChords.Expand(X11HotkeyChords.BASE_MODIFIER_MASK);

        Assert.Contains(X11HotkeyChords.BASE_MODIFIER_MASK | X11HotkeyChords.LOCK_MASK, masks);
        Assert.Contains(X11HotkeyChords.BASE_MODIFIER_MASK | X11HotkeyChords.MOD2_MASK, masks);
        Assert.Contains(X11HotkeyChords.BASE_MODIFIER_MASK | X11HotkeyChords.MOD5_MASK, masks);
    }

    [Fact]
    public void Expand_CoversAllThreeLampsAtOnce()
    {
        var masks = X11HotkeyChords.Expand(X11HotkeyChords.BASE_MODIFIER_MASK);

        Assert.Contains(
            X11HotkeyChords.BASE_MODIFIER_MASK | X11HotkeyChords.LOCK_MASK | X11HotkeyChords.MOD2_MASK | X11HotkeyChords.MOD5_MASK,
            masks);
    }

    [Fact]
    public void Expand_NeverDropsTheBaseBits()
    {
        foreach (var mask in X11HotkeyChords.Expand(X11HotkeyChords.BASE_MODIFIER_MASK))
        {
            Assert.Equal(X11HotkeyChords.BASE_MODIFIER_MASK, mask & X11HotkeyChords.BASE_MODIFIER_MASK);
        }
    }

    [Fact]
    public void Expand_AddsNothingButLockModifiers()
    {
        var lockBits = X11HotkeyChords.LOCK_MASK | X11HotkeyChords.MOD2_MASK | X11HotkeyChords.MOD5_MASK;

        foreach (var mask in X11HotkeyChords.Expand(X11HotkeyChords.BASE_MODIFIER_MASK))
        {
            Assert.Equal(0u, mask & ~(X11HotkeyChords.BASE_MODIFIER_MASK | lockBits));
        }
    }

    [Fact]
    public void Expand_IsAscending()
    {
        var masks = X11HotkeyChords.Expand(X11HotkeyChords.BASE_MODIFIER_MASK);

        for (var index = 1; index < masks.Length; index++)
        {
            Assert.True(masks[index] > masks[index - 1], "the subsets are enumerated in numeric order");
        }
    }

    [Fact]
    public void BaseModifierMask_IsControlAndShiftAndNothingElse()
    {
        // X.h: ShiftMask is bit 0 and ControlMask is bit 2, so Ctrl+Shift is 5.
        Assert.Equal(5u, X11HotkeyChords.BASE_MODIFIER_MASK);
    }

    [Fact]
    public void KeysymFor_MapsTheHotkeysToTheTopRowDigits()
    {
        Assert.Equal(X11HotkeyChords.KEYSYM_1, X11HotkeyChords.KeysymFor(GlobalHotkey.Screenshot));
        Assert.Equal(X11HotkeyChords.KEYSYM_2, X11HotkeyChords.KeysymFor(GlobalHotkey.ToggleRecording));
        Assert.Equal(X11HotkeyChords.KEYSYM_3, X11HotkeyChords.KeysymFor(GlobalHotkey.QuickCapture));
    }

    [Fact]
    public void KeysymFor_GivesEveryHotkeyItsOwnKey()
    {
        // Two hotkeys on one keysym is a grab that fires the wrong command, and it is the mistake a
        // copied switch arm makes.
        var keysyms = GlobalHotkeyChords.All.ToArray().Select(X11HotkeyChords.KeysymFor).ToList();

        Assert.Equal(keysyms.Count, keysyms.Distinct().Count());
        Assert.DoesNotContain((nuint)0, keysyms);
    }

    [Fact]
    public void Keysyms_AreTheAsciiCodePointsXDefines()
    {
        // XK_1, XK_2 and XK_3 are the ASCII values. Getting these wrong grabs some other key.
        Assert.Equal((nuint)'1', X11HotkeyChords.KEYSYM_1);
        Assert.Equal((nuint)'2', X11HotkeyChords.KEYSYM_2);
        Assert.Equal((nuint)'3', X11HotkeyChords.KEYSYM_3);
    }

    [Fact]
    public void EveryHotkey_HasAChordAndAnActionToPutInASentence()
    {
        // Both lookups are total over the enum with a discard arm, so a hotkey added and forgotten
        // here falls through to ToString() - which for the chord means "ToggleRecording" where
        // a sentence needs "Ctrl+Shift+2". The chord is the half that can be checked mechanically.
        foreach (var hotkey in GlobalHotkeyChords.All)
        {
            Assert.StartsWith("Ctrl+Shift+", GlobalHotkeyChords.Describe(hotkey), StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(GlobalHotkeyChords.DescribeAction(hotkey)));
        }
    }

    [Fact]
    public void PlainX11Session_IsSupportedWithNoCaveat()
    {
        Assert.Null(LinuxHotkeySupport.DescribeUnsupported(":0", null));
        Assert.Null(LinuxHotkeySupport.DescribeLimitation(":0", null));
    }

    [Fact]
    public void XWaylandSession_IsSupportedButCarriesTheXWaylandCaveat()
    {
        Assert.Null(LinuxHotkeySupport.DescribeUnsupported(":0", "wayland-0"));

        var limitation = LinuxHotkeySupport.DescribeLimitation(":0", "wayland-0");

        Assert.NotNull(limitation);
        Assert.Contains("XWayland", limitation, StringComparison.Ordinal);
        Assert.Contains(AppConstants.SHORTCUT_SCREENSHOT, limitation, StringComparison.Ordinal);
        Assert.Contains(AppConstants.SHORTCUT_TOGGLE_RECORDING, limitation, StringComparison.Ordinal);
    }

    [Fact]
    public void WaylandWithNoXServer_IsUnsupportedAndSaysWhy()
    {
        var reason = LinuxHotkeySupport.DescribeUnsupported(null, "wayland-0");

        Assert.NotNull(reason);
        Assert.Contains("Wayland", reason, StringComparison.Ordinal);
        Assert.Contains(AppConstants.SHORTCUT_SCREENSHOT, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void NoDisplayAtAll_IsUnsupportedAndNamesTheVariable()
    {
        var reason = LinuxHotkeySupport.DescribeUnsupported(null, null);

        Assert.NotNull(reason);
        Assert.Contains("$DISPLAY", reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public void AnEmptyDisplayVariable_CountsAsUnset(string? displayVariable)
    {
        // A shell exports DISPLAY= as an empty string often enough that treating it as set would
        // send the backend off to open a display that cannot exist.
        Assert.NotNull(LinuxHotkeySupport.DescribeUnsupported(displayVariable, null));
        Assert.Null(LinuxHotkeySupport.DescribeLimitation(displayVariable, "wayland-0"));
    }

    [Fact]
    public void AnEmptyWaylandVariable_DoesNotMakeAnX11SessionLookLikeWayland()
    {
        Assert.Null(LinuxHotkeySupport.DescribeUnsupported(":0", ""));
        Assert.Null(LinuxHotkeySupport.DescribeLimitation(":0", ""));
    }

    [Fact]
    public void EveryUnsupportedReason_NamesTheApplicationSoTheMessageStandsAlone()
    {
        // These sentences are shown in the status strip with nothing around them.
        Assert.Contains(AppConstants.APP_NAME, LinuxHotkeySupport.DescribeUnsupported(null, null)!, StringComparison.Ordinal);
        Assert.Contains(AppConstants.APP_NAME, LinuxHotkeySupport.DescribeUnsupported(null, "wayland-0")!, StringComparison.Ordinal);
        Assert.Contains(AppConstants.APP_NAME, LinuxHotkeySupport.DescribeLimitation(":0", "wayland-0")!, StringComparison.Ordinal);
    }

    [Fact]
    public void RefusedGrabs_NoneRefused_HasNothingToSay()
    {
        Assert.Null(LinuxHotkeySupport.DescribeRefusedGrabs([]));
    }

    [Fact]
    public void RefusedGrabs_NamesOnlyTheChordThatWasRefused()
    {
        // One chord owned elsewhere must not read as all three being lost.
        var reason = LinuxHotkeySupport.DescribeRefusedGrabs([GlobalHotkey.ToggleRecording]);

        Assert.NotNull(reason);
        Assert.Contains(GlobalHotkeyChords.Describe(GlobalHotkey.ToggleRecording), reason, StringComparison.Ordinal);
        Assert.DoesNotContain(GlobalHotkeyChords.Describe(GlobalHotkey.Screenshot), reason, StringComparison.Ordinal);
        Assert.DoesNotContain(GlobalHotkeyChords.Describe(GlobalHotkey.QuickCapture), reason, StringComparison.Ordinal);
        Assert.Contains(AppConstants.APP_NAME, reason, StringComparison.Ordinal);
    }
}
