using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Why shell tests' keys once went astray under load, and that they no longer do: the headless platform has one keyboard
/// for every window, so a key pressed on one window goes to whichever window holds focus. Another test's window opening
/// while a test waited took focus, and the test's next key landed there.
/// </summary>
public sealed class HeadlessKeyRoutingTests
{
    [Fact]
    public Task Press_GoesToTheWindowItIsPressedOn_EvenWhenAnotherWindowTookFocusAsync() =>
        TestHeadless.Session.Value.Dispatch(
            () =>
            {
                var (mine, minePressed) = Open();
                var (other, otherPressed) = Open();
                try
                {
                    // What used to happen: focus in the other window, and a key "on" this one goes there instead.
                    other.Focus();
                    Dispatcher.UIThread.RunJobs();
                    mine.KeyPressQwerty(PhysicalKey.Delete, RawInputModifiers.None);
                    mine.KeyReleaseQwerty(PhysicalKey.Delete, RawInputModifiers.None);
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal((0, 1), (minePressed(), otherPressed()));

                    // The shared helper brings focus back first, as a user's keys always go to the window they look at.
                    other.Focus();
                    Dispatcher.UIThread.RunJobs();
                    HeadlessShell.Press(mine, PhysicalKey.Delete, RawInputModifiers.None);
                    Assert.Equal((1, 1), (minePressed(), otherPressed()));
                }
                finally
                {
                    mine.Close();
                    other.Close();
                }

                return true;
            },
            CancellationToken.None);

    private static (Window Window, Func<int> Pressed) Open()
    {
        var pressed = 0;
        Window window = new() { Width = 200, Height = 100, Focusable = true };
        window.KeyDown += (_, _) => pressed++;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, () => pressed);
    }
}
