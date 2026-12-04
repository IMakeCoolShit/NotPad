using System.Text;
using NotPad.Core;
using NotPad.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>Move Data Folder through the real shell: a move is only armed once the restart can actually happen.</summary>
public sealed class DataFolderMoveShellTests
{
    [Fact]
    public async Task MoveDataFolder_UnsavedEditsCancelled_DoesNotScheduleTheMoveAsync()
    {
        var file = Path.Combine(Path.GetTempPath(), "notpad-move-unsaved-" + Guid.NewGuid().ToString("N") + ".log");
        var defaultRoot = Path.Combine(Path.GetTempPath(), "notpad-move-default-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(Path.GetTempPath(), "notpad-move-target-" + Guid.NewGuid().ToString("N"));
        await WriteLargeTextFileAsync(file);
        ScriptedDialogs dialogs = new() { ConfirmAnswer = true, FolderAnswer = target, SaveChangesAnswer = SaveChangesResult.Cancel };
        try
        {
            await TestHeadless.Session.Value.Dispatch(
                async () =>
                {
                    using TestEnvironment environment = new();

                    // A scratch default root, so the pointer files this test guards never touch the real one.
                    AppPaths paths = new(defaultRoot);
                    var (window, viewModel, services) = await HeadlessShell.StartAsync(dialogs, paths: paths);
                    try
                    {
                        await HeadlessShell.SettleUntilAsync(() => viewModel.OpenTabs.Count == 1);
                        await viewModel.OpenFileIntoSelectedTabAsync(file);
                        await HeadlessShell.SettleUntilAsync(() => viewModel.SelectedTab is { IsHugeFile: true, HugeFile.Document: not null });
                        viewModel.SelectedTab!.HugeFile!.CommitLineEdit(0, "edited");
                        var closed = false;
                        window.Closed += (_, _) => closed = true;

                        await viewModel.MoveDataFolderCommand.ExecuteAsync(null);
                        await HeadlessShell.PumpAsync(300);

                        Assert.Single(dialogs.SaveChangesPrompts);
                        Assert.False(closed);
                        Assert.False(File.Exists(Path.Combine(defaultRoot, AppConstants.DATA_LOCATION_FILE_NAME)));
                        Assert.False(File.Exists(Path.Combine(defaultRoot, AppConstants.DATA_MOVE_FROM_FILE_NAME)));
                    }
                    finally
                    {
                        await viewModel.ShutdownAsync();
                        window.Close();
                        viewModel.Dispose();
                        services.Dispose();
                    }

                    return true;
                },
                CancellationToken.None);
        }
        finally
        {
            File.Delete(file);
            if (Directory.Exists(defaultRoot))
            {
                Directory.Delete(defaultRoot, recursive: true);
            }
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
