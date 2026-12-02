using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Xunit;

namespace NotPad.Tests;

/// <summary>Ctrl+wheel over the real shell's editor zooms through the View menu's commands.</summary>
public sealed class ZoomShellTests
{
    [Fact]
    public Task CtrlWheel_OverEditor_ChangesStatusBarFontSizeAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            await HeadlessShell.PumpAsync(100);
            var before = viewModel.EditorFontSize;
            var editor = window.EditorHost.Editor;
            var middle = editor.TranslatePoint(new Point(editor.Bounds.Width / 2, editor.Bounds.Height / 2), window);
            Assert.NotNull(middle);

            window.MouseWheel(middle.Value, new Vector(0, 1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            await HeadlessShell.SettleUntilAsync(() => viewModel.EditorFontSize == before + 1);
            Assert.Contains(StatusTexts(window), text => text == SizeText(before + 1));

            window.MouseWheel(middle.Value, new Vector(0, -1), RawInputModifiers.Control);
            Dispatcher.UIThread.RunJobs();
            await HeadlessShell.SettleUntilAsync(() => viewModel.EditorFontSize == before);
            Assert.Contains(StatusTexts(window), text => text == SizeText(before));
        });

    private static string SizeText(int size) => size.ToString(CultureInfo.InvariantCulture) + " pt";

    private static IEnumerable<string?> StatusTexts(Window window) =>
        window.GetLogicalDescendants().OfType<TextBlock>().Select(block => block.Text);
}
