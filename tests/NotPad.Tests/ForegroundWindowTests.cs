using NotPad.Core.Focus;
using NotPad.Core.Focus.Windows;
using Xunit;

namespace NotPad.Tests;

/// <summary>The focus helpers never hand back this process's own window and never act on a null handle.</summary>
/// <remarks>Restoring a real window is not tested: that would move focus on the desktop running the tests.</remarks>
public sealed class ForegroundWindowTests
{
    [Fact]
    public void TryRestore_Zero_IsFalse() => Assert.False(ForegroundWindow.TryRestore(0));

    [Fact]
    public void Capture_OwnWindow_IsZero()
    {
        var window = ForegroundWindow.Capture();

        // On Windows the foreground belongs to some other process, or is zero; never to this one. Elsewhere, always zero.
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(0, window);
        }
        else if (window != 0)
        {
            _ = NativeMethodsFocus.GetWindowThreadProcessId(window, out var processId);
            Assert.NotEqual((uint)Environment.ProcessId, processId);
        }

        Assert.False(ForegroundWindow.TryGetWindowCentre(0, out _, out _));
    }
}
