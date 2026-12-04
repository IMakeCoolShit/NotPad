using Xunit;

namespace NotPad.Tests;

/// <summary>Save as through the real shell: a file never ends up bound to two notes.</summary>
public sealed class SaveAsShellTests
{
    private const string OWNER_TEXT = "the owner's text";

    [Fact]
    public async Task SaveAs_OntoAnotherNotesFile_IsRefusedAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "notpad-save-as-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(path, OWNER_TEXT);
        ScriptedDialogs dialogs = new() { SaveFileAnswer = path };
        try
        {
            await HeadlessShell.RunAsync(
                async (_, viewModel, _) =>
                {
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    var owner = viewModel.SelectedTab!;
                    Assert.Equal(path, owner.LinkedFilePath);

                    // The owner is open in a tab.
                    await viewModel.NewNoteCommand.ExecuteAsync(null);
                    var other = viewModel.SelectedTab!;
                    Assert.NotSame(owner, other);
                    await viewModel.SaveAsCommand.ExecuteAsync(null);

                    Assert.Single(dialogs.Errors);
                    Assert.Null(other.LinkedFilePath);

                    // The owner is closed but still bound to the file.
                    viewModel.SelectedTab = owner;
                    await viewModel.CloseTabCommand.ExecuteAsync(null);
                    viewModel.SelectedTab = other;
                    await viewModel.SaveAsCommand.ExecuteAsync(null);

                    Assert.Equal(2, dialogs.Errors.Count);
                    Assert.Null(other.LinkedFilePath);
                    Assert.Equal(OWNER_TEXT, await File.ReadAllTextAsync(path));
                },
                dialogs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task DropIntoEmptyNote_FileOfAClosedNote_ReopensThatNoteAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "notpad-drop-owned-" + Guid.NewGuid().ToString("N") + ".txt");
        await File.WriteAllTextAsync(path, OWNER_TEXT);
        ScriptedDialogs dialogs = new();
        try
        {
            await HeadlessShell.RunAsync(
                async (_, viewModel, _) =>
                {
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    var ownerId = viewModel.SelectedTab!.Id;
                    await viewModel.CloseTabCommand.ExecuteAsync(null);

                    await viewModel.NewNoteCommand.ExecuteAsync(null);
                    var empty = viewModel.SelectedTab!;
                    await viewModel.OpenFileIntoSelectedTabAsync(path);

                    Assert.Null(empty.LinkedFilePath);
                    Assert.Equal(ownerId, viewModel.SelectedTab!.Id);
                    Assert.Equal(path, viewModel.SelectedTab.LinkedFilePath);
                },
                dialogs);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
