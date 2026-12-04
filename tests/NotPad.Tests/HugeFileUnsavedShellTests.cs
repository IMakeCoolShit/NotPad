using System.Text;
using NotPad.Core;
using NotPad.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>Unsaved edits in a huge-file tab through the real shell: they are never dropped without the user's say.</summary>
public sealed class HugeFileUnsavedShellTests
{
    [Fact]
    public async Task CloseTab_SaveFails_KeepsTheTabOpenAsync()
    {
        var path = NewPath();
        await WriteLargeTextFileAsync(path);
        ScriptedDialogs dialogs = new() { SaveChangesAnswer = SaveChangesResult.Save };
        try
        {
            await HeadlessShell.RunAsync(
                async (_, viewModel, _) =>
                {
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { IsHugeFile: true, HugeFile.Document: not null });
                    var tab = viewModel.SelectedTab!;
                    tab.HugeFile!.CommitLineEdit(0, "edited");

                    // A read-only file makes the in-place save fail.
                    File.SetAttributes(path, FileAttributes.ReadOnly);
                    await viewModel.CloseTabCommand.ExecuteAsync(null);

                    Assert.Single(dialogs.SaveChangesPrompts);
                    Assert.Contains(tab, viewModel.OpenTabs);
                    Assert.True(tab.HugeFile.IsModified);
                    File.SetAttributes(path, FileAttributes.Normal);
                },
                dialogs);
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Quit_Cancel_KeepsTheAppAndTheEditsAsync()
    {
        var path = NewPath();
        await WriteLargeTextFileAsync(path);
        ScriptedDialogs dialogs = new() { SaveChangesAnswer = SaveChangesResult.Cancel };
        try
        {
            await HeadlessShell.RunAsync(
                async (window, viewModel, _) =>
                {
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { IsHugeFile: true, HugeFile.Document: not null });
                    var tab = viewModel.SelectedTab!;
                    tab.HugeFile!.CommitLineEdit(0, "edited");
                    var closed = false;
                    window.Closed += (_, _) => closed = true;

                    window.Close();
                    await HeadlessShell.SettleUntilAsync(() => dialogs.SaveChangesPrompts.Count == 1);
                    await HeadlessShell.PumpAsync(300);

                    Assert.False(closed);
                    Assert.Contains(tab, viewModel.OpenTabs);
                    Assert.True(tab.HugeFile.IsModified);
                },
                dialogs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CloseTab_WhileTheFileIsSaving_SaysWhyItStaysOpenAsync()
    {
        var path = NewPath();
        await WriteLargeTextFileAsync(path);
        try
        {
            await HeadlessShell.RunAsync(
                async (_, viewModel, _) =>
                {
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { IsHugeFile: true, HugeFile.Document: not null });
                    var tab = viewModel.SelectedTab!;
                    tab.HugeFile!.IsBusy = true;

                    await viewModel.CloseTabCommand.ExecuteAsync(null);

                    Assert.Contains(tab, viewModel.OpenTabs);
                    Assert.Contains("finish saving", viewModel.StatusBar.WarningText);
                    tab.HugeFile.IsBusy = false;
                });
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string NewPath() =>
        Path.Combine(Path.GetTempPath(), "notpad-unsaved-huge-" + Guid.NewGuid().ToString("N") + ".log");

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
