using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using NotPad.Models;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The box's window behaviour, off-screen: toggling, hiding on focus loss, keys that always work, and growth.</summary>
/// <remarks>Focus restore goes through the window's seam; nothing here moves focus on the real desktop.</remarks>
public sealed class QuickCaptureWindowHeadlessTests
{
    private const nint PREVIOUS_WINDOW = 4242;
    private const int SETTLE_MS = 100;

    [Fact]
    public Task Toggle_ActiveBox_HidesAndInactiveBox_ActivatesAsync() =>
        WithBoxAsync(async (_, box, _, restored, _) =>
        {
            box.Toggle(PREVIOUS_WINDOW);
            await HeadlessShell.PumpAsync(SETTLE_MS);
            Assert.True(box.IsBoxActive);

            box.Toggle(PREVIOUS_WINDOW);
            Assert.False(box.IsVisible);
            Assert.Equal([PREVIOUS_WINDOW], restored);

            box.Toggle(PREVIOUS_WINDOW);
            await HeadlessShell.PumpAsync(SETTLE_MS);
            Assert.True(box.IsVisible);

            // Headless does not always re-activate a window shown again: that is the visible-but-inactive box, which the
            // chord must bring forward rather than hide. An active one, the chord hides.
            var active = box.IsBoxActive;
            box.Toggle(PREVIOUS_WINDOW);
            Assert.Equal(!active, box.IsVisible);
            if (!box.IsVisible)
            {
                box.Toggle(PREVIOUS_WINDOW);
                await HeadlessShell.PumpAsync(SETTLE_MS);
            }

            var restoredBefore = restored.Count;
            LoseFocus(box);
            Assert.False(box.IsVisible);
            Assert.Equal(restoredBefore, restored.Count);
        });

    [Fact]
    public Task Deactivated_HidesAndKeepsTheTextAsync() =>
        WithBoxAsync(async (_, box, capture, restored, _) =>
        {
            box.ShowForJot(PREVIOUS_WINDOW);
            await HeadlessShell.SettleUntilAsync(() => box.IsBoxActive);
            capture.Text = "half typed";

            LoseFocus(box);
            await HeadlessShell.SettleUntilAsync(() => !box.IsVisible);

            Assert.Equal("half typed", capture.Text);
            Assert.Empty(restored);
        });

    [Fact]
    public Task NoTarget_EscapeStillHidesAndCtrlTStillOpensThePickerAsync() =>
        WithBoxAsync(async (_, box, capture, _, _) =>
        {
            capture.Target = QuickCaptureTarget.Note;
            box.ShowForJot(PREVIOUS_WINDOW);
            await ShowAndFocusAsync(box);
            Assert.False(capture.HasTarget);
            Assert.True(box.FindControl<TextBox>("Input")!.IsEnabled);

            HeadlessShell.Press(box, PhysicalKey.T, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => capture.Picker.IsOpen);

            HeadlessShell.Press(box, PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(capture.Picker.IsOpen);
            Assert.True(box.IsVisible);

            box.FindControl<TextBox>("Input")!.Focus();
            HeadlessShell.Press(box, PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(box.IsVisible);
        });

    [Fact]
    public Task F5_OverASelection_ReplacesItAndUndoRemovesOnlyTheStampAsync() =>
        WithBoxAsync(async (_, box, capture, _, _) =>
        {
            capture.Text = "meet at TIME today";
            box.ShowForJot(PREVIOUS_WINDOW);
            var input = await ShowAndFocusAsync(box);
            input.SelectionStart = 8;
            input.SelectionEnd = 12;

            HeadlessShell.Press(box, PhysicalKey.F5, RawInputModifiers.None);

            Assert.StartsWith("meet at ", capture.Text, StringComparison.Ordinal);
            Assert.EndsWith(" today", capture.Text, StringComparison.Ordinal);
            Assert.DoesNotContain("TIME", capture.Text, StringComparison.Ordinal);

            input.Undo();
            Assert.Equal("meet at TIME today", input.Text);
        });

    [Fact]
    public Task Enter_Sends_ShiftEnter_Breaks_CtrlEnter_SendsAndHidesAsync() =>
        WithBoxAsync(async (_, box, capture, _, inboxText) =>
        {
            box.ShowForJot(PREVIOUS_WINDOW);
            await ShowAndFocusAsync(box);

            box.KeyTextInput("one");
            HeadlessShell.Press(box, PhysicalKey.Enter, RawInputModifiers.Shift);
            box.KeyTextInput("two");
            Assert.Contains("one", capture.Text, StringComparison.Ordinal);
            Assert.Contains("two", capture.Text, StringComparison.Ordinal);
            Assert.Contains('\n', capture.Text.Replace("\r", string.Empty, StringComparison.Ordinal));

            HeadlessShell.Press(box, PhysicalKey.Enter, RawInputModifiers.None);
            await HeadlessShell.SettleUntilAsync(() => capture.CanUndoLastJot);
            Assert.Equal(string.Empty, capture.Text);
            Assert.True(box.IsVisible);

            box.KeyTextInput("three");
            HeadlessShell.Press(box, PhysicalKey.Enter, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => !box.IsVisible);
            Assert.EndsWith("three\n", await inboxText(), StringComparison.Ordinal);
        });

    [Fact]
    public Task CtrlEnter_SendsHidesAndAsksToRestoreFocusAsync() =>
        WithBoxAsync(async (_, box, capture, restored, _) =>
        {
            box.ShowForJot(PREVIOUS_WINDOW);
            await ShowAndFocusAsync(box);
            capture.Text = "and go";

            HeadlessShell.Press(box, PhysicalKey.Enter, RawInputModifiers.Control);
            await HeadlessShell.SettleUntilAsync(() => !box.IsVisible);

            Assert.Equal([PREVIOUS_WINDOW], restored);
        });

    [Fact]
    public Task ApplicationShutdownClose_IsNotCancelledAsync() =>
        WithBoxAsync(async (_, box, _, _, _) =>
        {
            var closed = false;
            box.Closed += (_, _) => closed = true;
            box.ShowForJot(PREVIOUS_WINDOW);
            await ShowAndFocusAsync(box);

            box.Close();

            Assert.True(closed);
        });

    [Fact]
    public Task LongText_GrowsTheBoxUpToTheCapAsync() =>
        WithBoxAsync(async (_, box, capture, _, _) =>
        {
            box.ShowForJot(PREVIOUS_WINDOW);
            await ShowAndFocusAsync(box);
            box.MaxHeight = 400;
            await HeadlessShell.PumpAsync(50);
            var empty = box.Bounds.Height;

            capture.Text = string.Join("\n", Enumerable.Range(0, 8).Select(i => $"line {i}"));
            await HeadlessShell.PumpAsync(50);
            var some = box.Bounds.Height;

            capture.Text = string.Join("\n", Enumerable.Range(0, 200).Select(i => $"line {i}"));
            await HeadlessShell.PumpAsync(50);

            Assert.True(some > empty, $"8 lines should grow the box: {empty} -> {some}");
            Assert.True(box.Bounds.Height <= 400, $"The box grew past its cap: {box.Bounds.Height}");
        });

    /// <summary>Runs <paramref name="body"/> with the real shell and a box over its quick-capture ViewModel.</summary>
    /// <remarks>The last argument reads the Inbox note's text, through its tab when it is open.</remarks>
    private static Task WithBoxAsync(Func<Window, QuickCaptureWindow, QuickCaptureViewModel, List<nint>, Func<Task<string>>, Task> body) =>
        HeadlessShell.RunAsync(async (shell, viewModel, services) =>
        {
            var capture = await viewModel.EnsureQuickCaptureAsync();
            List<nint> restored = [];
            QuickCaptureWindow box = new()
            {
                DataContext = capture,
                RestoreFocus = window =>
                {
                    restored.Add(window);
                    return true;
                }
            };

            async Task<string> InboxTextAsync()
            {
                var inboxId = await viewModel.Inbox.GetOrCreateAsync(CancellationToken.None);
                if (viewModel.FindOpenTab(inboxId) is { } tab)
                {
                    return tab.GetContentForSave();
                }

                var note = await services.NoteRows.GetAsync(inboxId, CancellationToken.None);
                Assert.NotNull(note);
                return note.Content;
            }

            try
            {
                box.Prewarm();
                shell.Show();
                await body(shell, box, capture, restored, InboxTextAsync);
            }
            finally
            {
                box.Close();
            }
        });

    /// <summary>What the platform reports when the user clicks into another application; headless has no other one.</summary>
    private static void LoseFocus(QuickCaptureWindow box) => box.HandleFocusLost();

    private static async Task<TextBox> ShowAndFocusAsync(QuickCaptureWindow box)
    {
        var input = box.FindControl<TextBox>("Input")!;
        await HeadlessShell.SettleUntilAsync(() => box.IsVisible);
        await HeadlessShell.PumpAsync(20);
        input.Focus();
        await HeadlessShell.SettleUntilAsync(() => input.IsKeyboardFocusWithin);
        return input;
    }
}
