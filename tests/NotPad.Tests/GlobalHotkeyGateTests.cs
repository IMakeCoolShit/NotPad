using NotPad.Core.Hotkeys;
using Xunit;

namespace NotPad.Tests;

/// <summary>Pins the one thing standing between one keypress and two screenshots.</summary>
/// <remarks>
/// <para>
/// The gate exists as insurance against an assumption about two operating systems' input stacks —
/// that <c>RegisterHotKey</c> and <c>XGrabKey</c> both take the chord away from ordinary keyboard
/// input, so the window key binding and the global path cannot both see one press. If that
/// assumption is ever false on some configuration, this type is what turns two captures into one,
/// and it is also what absorbs X11 key auto-repeat on a server with no detectable auto-repeat.
/// </para>
/// <para>
/// The class of bug these catch is a gate that is either too eager — refusing a deliberate
/// screenshot-then-record, or refusing every press for ever after one odd timestamp — or too
/// slack, letting a held key produce a burst.
/// </para>
/// </remarks>
public sealed class GlobalHotkeyGateTests
{
    private readonly GlobalHotkeyGate _gate = new();

    [Fact]
    public void FirstPress_IsAlwaysAccepted()
    {
        Assert.True(_gate.TryAccept(GlobalHotkey.Screenshot, 0));
    }

    [Fact]
    public void SecondPressInsideTheWindow_IsRefused()
    {
        Assert.True(_gate.TryAccept(GlobalHotkey.Screenshot, 1_000));
        Assert.False(_gate.TryAccept(GlobalHotkey.Screenshot, 1_000 + GlobalHotkeyGate.REPEAT_SUPPRESSION_MS - 1));
    }

    [Fact]
    public void SecondPressExactlyOnTheBoundary_IsAccepted()
    {
        // The window is "less than", so the millisecond the suppression expires is a working press
        // rather than the last refused one.
        Assert.True(_gate.TryAccept(GlobalHotkey.Screenshot, 1_000));
        Assert.True(_gate.TryAccept(GlobalHotkey.Screenshot, 1_000 + GlobalHotkeyGate.REPEAT_SUPPRESSION_MS));
    }

    [Fact]
    public void RefusedPress_DoesNotExtendTheWindow()
    {
        // A held key produces a stream of presses. If each refusal restarted the timer, releasing
        // and pressing again would stay refused for as long as the user kept leaning on the key.
        Assert.True(_gate.TryAccept(GlobalHotkey.Screenshot, 0));

        for (var timestampMs = 10; timestampMs < GlobalHotkeyGate.REPEAT_SUPPRESSION_MS; timestampMs += 10)
        {
            Assert.False(_gate.TryAccept(GlobalHotkey.Screenshot, timestampMs));
        }

        Assert.True(_gate.TryAccept(GlobalHotkey.Screenshot, GlobalHotkeyGate.REPEAT_SUPPRESSION_MS));
    }

    [Fact]
    public void HeldChordForThreeSeconds_ProducesOneAcceptancePerWindowAndNoMore()
    {
        // 3000 ms of 30 ms auto-repeat is 100 presses. At a 200 ms window that is 16 acceptances,
        // not 100 - and, crucially, not zero.
        var accepted = 0;

        for (var timestampMs = 0; timestampMs < 3_000; timestampMs += 30)
        {
            if (_gate.TryAccept(GlobalHotkey.Screenshot, timestampMs))
            {
                accepted++;
            }
        }

        Assert.True(accepted > 0, "a held chord must still take at least the first shot");
        Assert.True(accepted <= 3_000 / GlobalHotkeyGate.REPEAT_SUPPRESSION_MS + 1, "a held chord must not produce a burst");
    }

    [Fact]
    public void TheTwoHotkeys_AreIndependent()
    {
        // Taking a screenshot and immediately starting a recording is a normal thing to do, and a
        // single shared timestamp would silently refuse the second one.
        Assert.True(_gate.TryAccept(GlobalHotkey.Screenshot, 500));
        Assert.True(_gate.TryAccept(GlobalHotkey.ToggleRecording, 501));
    }

    [Fact]
    public void ToggleRecording_IsSuppressedOnItsOwnTimeline()
    {
        Assert.True(_gate.TryAccept(GlobalHotkey.ToggleRecording, 500));
        Assert.False(_gate.TryAccept(GlobalHotkey.ToggleRecording, 600));
        Assert.True(_gate.TryAccept(GlobalHotkey.ToggleRecording, 700));
    }

    [Fact]
    public void ATimestampThatWentBackwards_FailsOpenRatherThanLockingTheGate()
    {
        // Unreachable from Environment.TickCount64, which is monotonic. The behaviour still matters:
        // treating a negative elapsed time as "inside the window" is a gate that refuses every press
        // for the rest of the session.
        Assert.True(_gate.TryAccept(GlobalHotkey.Screenshot, 10_000));
        Assert.True(_gate.TryAccept(GlobalHotkey.Screenshot, 5_000));
        Assert.False(_gate.TryAccept(GlobalHotkey.Screenshot, 5_050));
    }

    [Fact]
    public void ConcurrentPresses_AcceptExactlyOne()
    {
        // The Windows backend raises Pressed from the window procedure and the X11 backend from its
        // own thread, so the gate is explicitly documented as thread-safe. Without the lock, two
        // threads can both read "no previous press" and both act.
        var accepted = 0;

        Parallel.For(0, 64, _ =>
        {
            if (_gate.TryAccept(GlobalHotkey.Screenshot, 42))
            {
                Interlocked.Increment(ref accepted);
            }
        });

        Assert.Equal(1, accepted);
    }
}
