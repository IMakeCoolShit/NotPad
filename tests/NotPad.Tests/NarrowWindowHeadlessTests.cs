using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;
using NotPad.Core;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>The shell on a narrow window, as a portrait screen or a window snapped to a third gives it: nothing runs off an edge.</summary>
public sealed class NarrowWindowHeadlessTests
{
    [Fact]
    public Task EmptyStateHints_WrapInsteadOfCuttingOff_OnTheNarrowestSidePanelAsync() => HeadlessShell.RunAsync(async (window, viewModel, _) =>
    {
        window.Width = 600;
        window.Height = 1000;
        viewModel.SidePanelColumnWidth = AppConstants.MIN_SIDE_PANEL_WIDTH;
        await HeadlessShell.PumpAsync(300);

        var panel = window.GetVisualDescendants().OfType<AttachmentsPanelView>().Single();
        string[] hints = ["Nothing attached yet.", "Drop files here", "Paste with Ctrl+Shift+V", "Screenshot with Ctrl+Shift+1"];
        var blocks = panel.GetVisualDescendants().OfType<TextBlock>()
            .Where(block => block.IsEffectivelyVisible && hints.Any(hint => block.Text?.EndsWith(hint, StringComparison.Ordinal) == true))
            .ToList();

        Assert.Equal(hints.Length, blocks.Count);
        foreach (var block in blocks)
        {
            Assert.Equal(TextWrapping.Wrap, block.TextWrapping);

            // Every line of it is inside the panel: nothing runs off its right edge.
            var right = block.TranslatePoint(new Avalonia.Point(block.Bounds.Width, 0), panel)!.Value.X;
            Assert.True(right <= panel.Bounds.Width + 0.5, $"\"{block.Text}\" ends at {right}, past the panel's {panel.Bounds.Width}");
            Assert.True(block.TextLayout.WidthIncludingTrailingWhitespace <= block.Bounds.Width + 0.5, $"\"{block.Text}\" is cut off");
        }
    });

    [Fact]
    public Task TabStrip_KeepsTheSelectedTabAndNewTabButtonInSight_OnANarrowWindowAsync() => HeadlessShell.RunAsync(async (window, viewModel, _) =>
    {
        window.Width = 600;
        window.Height = 1000;
        viewModel.SidePanelColumnWidth = 200;
        for (var index = 0; index < 5; index++)
        {
            var count = viewModel.OpenTabs.Count;
            await viewModel.NewNoteCommand.ExecuteAsync(null);
            await HeadlessShell.SettleUntilAsync(() => viewModel.OpenTabs.Count == count + 1);
        }

        await HeadlessShell.PumpAsync(300);

        var strip = window.FindControl<TabStrip>("NoteTabStrip")!;
        var selected = strip.ContainerFromIndex(strip.SelectedIndex)!;
        var newTab = window.FindControl<Button>("NewTabButton")!;
        var rowRight = window.FindControl<Grid>("TabRow")!.TranslatePoint(new Point(window.FindControl<Grid>("TabRow")!.Bounds.Width, 0), window)!.Value.X;
        var scroller = window.FindControl<ScrollViewer>("TabScroller")!;
        var scrollerLeft = scroller.TranslatePoint(default, window)!.Value.X;
        var scrollerRight = scrollerLeft + scroller.Bounds.Width;

        Assert.True(scroller.Extent.Width > scroller.Viewport.Width, "five tabs should not fit on this window");
        var tabLeft = selected.TranslatePoint(default, window)!.Value.X;
        var tabRight = selected.TranslatePoint(new Point(selected.Bounds.Width, 0), window)!.Value.X;
        Assert.True(tabLeft >= scrollerLeft - 0.5 && tabRight <= scrollerRight + 0.5, $"the selected tab ({tabLeft}..{tabRight}) is outside the strip ({scrollerLeft}..{scrollerRight})");
        var newTabRight = newTab.TranslatePoint(new Point(newTab.Bounds.Width, 0), window)!.Value.X;
        Assert.True(newTabRight <= rowRight + 0.5, $"the new-tab button ends at {newTabRight}, past the row's {rowRight}");
    });

    [Fact]
    public Task StatusBar_KeepsLineNumbersWhole_OnANarrowWindowAsync() => HeadlessShell.RunAsync(async (window, _, _) =>
    {
        window.Width = 600;
        window.Height = 1000;
        await HeadlessShell.PumpAsync(300);

        var row = window.FindControl<DockPanel>("StatusBarRow")!;
        var lineNumbers = row.GetVisualDescendants().OfType<CheckBox>().Single(box => box.Content as string == "Line numbers");
        Assert.True(lineNumbers.IsEffectivelyVisible);
        var right = lineNumbers.TranslatePoint(new Avalonia.Point(lineNumbers.Bounds.Width, 0), window)!.Value.X;
        Assert.True(right <= window.Bounds.Width, $"\"Line numbers\" ends at {right}, past the window's {window.Bounds.Width}");
        Assert.True(lineNumbers.Bounds.Width >= lineNumbers.DesiredSize.Width - 0.5, "\"Line numbers\" is squeezed");
    });
}
