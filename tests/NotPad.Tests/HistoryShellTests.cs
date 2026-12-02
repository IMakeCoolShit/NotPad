using System.Text;
using Avalonia.Input;
using NotPad.Core;
using NotPad.ViewModels;
using NotPad.Views;
using Xunit;

namespace NotPad.Tests;

/// <summary>Version history through the real shell: Ctrl+Shift+H, the tab menu, and no history for a huge file.</summary>
public sealed class HistoryShellTests
{
    [Fact]
    public Task CtrlShiftH_OpensHistoryForCurrentNoteAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            var tab = viewModel.SelectedTab;
            Assert.NotNull(tab);
            Assert.True(viewModel.CanShowHistory);

            HeadlessShell.Press(window, PhysicalKey.H, RawInputModifiers.Control | RawInputModifiers.Shift);
            await HeadlessShell.SettleUntilAsync(() => window.OwnedWindows.OfType<HistoryWindow>().Any());

            var history = window.OwnedWindows.OfType<HistoryWindow>().Single();
            var model = Assert.IsType<HistoryViewModel>(history.DataContext);
            Assert.Equal(tab.Id, model.NoteId);
            Assert.Equal($"Version history - {tab.Title}", history.Title);

            history.Close();
            await HeadlessShell.SettleUntilAsync(() => !window.OwnedWindows.OfType<HistoryWindow>().Any());
        });

    [Fact]
    public Task TabContextMenu_ShowHistoryAsync() =>
        HeadlessShell.RunAsync(async (window, viewModel, _) =>
        {
            var first = viewModel.SelectedTab;
            Assert.NotNull(first);
            await viewModel.NewNoteCommand.ExecuteAsync(null);
            Assert.NotSame(first, viewModel.SelectedTab);

            // What the tab strip's "Version History..." item runs, on a tab that is not the selected one.
            first.RequestTabCommandCommand.Execute(TabCommand.ShowHistory);
            await HeadlessShell.SettleUntilAsync(() => window.OwnedWindows.OfType<HistoryWindow>().Any());

            Assert.Same(first, viewModel.SelectedTab);
            var history = window.OwnedWindows.OfType<HistoryWindow>().Single();
            Assert.Equal(first.Id, Assert.IsType<HistoryViewModel>(history.DataContext).NoteId);

            history.Close();
            await HeadlessShell.SettleUntilAsync(() => !window.OwnedWindows.OfType<HistoryWindow>().Any());
        });

    [Fact]
    public async Task HugeFileTab_CtrlShiftH_SaysHistoryIsNotKeptAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "notpad-history-huge-" + Guid.NewGuid().ToString("N") + ".log");
        await WriteLargeTextFileAsync(path);
        try
        {
            await HeadlessShell.RunAsync(async (window, viewModel, _) =>
            {
                await viewModel.OpenFileIntoSelectedTabAsync(path);
                await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { IsHugeFile: true });

                Assert.False(viewModel.CanShowHistory);
                var huge = viewModel.SelectedTab;
                Assert.NotNull(huge);
                Assert.False(huge.CanShowHistory);

                // The chord is never silently disabled: it says why there is no history.
                HeadlessShell.Press(window, PhysicalKey.H, RawInputModifiers.Control | RawInputModifiers.Shift);
                await HeadlessShell.SettleUntilAsync(
                    () => viewModel.StatusBar.WarningText == MainWindowViewModel.HISTORY_UNAVAILABLE_MESSAGE);
                Assert.Empty(window.OwnedWindows.OfType<HistoryWindow>());

                // The tab menu path refuses too, with a status rather than a window.
                huge.RequestTabCommandCommand.Execute(TabCommand.ShowHistory);
                await HeadlessShell.PumpAsync(300);
                Assert.Empty(window.OwnedWindows.OfType<HistoryWindow>());
                Assert.False(string.IsNullOrEmpty(viewModel.StatusBar.WarningText));
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Just past the size where a file opens in the huge-file editor; short lines so indexing is quick.</summary>
    private static async Task WriteLargeTextFileAsync(string path)
    {
        var line = new UTF8Encoding(false).GetBytes("a fairly ordinary log line for the huge-file editor\n");
        await using var stream = File.Create(path);
        long written = 0;
        while (written <= AppConstants.LARGE_TEXT_FILE_BYTES)
        {
            await stream.WriteAsync(line);
            written += line.Length;
        }
    }
}
