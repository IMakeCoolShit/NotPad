using System.Globalization;
using NotPad.Core.LargeFiles;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Save through the real shell: a linked file changed by another editor is never overwritten unasked.</summary>
public sealed class ExternalFileChangeShellTests
{
    private const string OPENED_TEXT = "as opened";
    private const string THEIR_TEXT = "saved by another editor";
    private const string TYPED_TEXT = "typed here ";

    [Fact]
    public async Task Save_FileChangedOutside_AsksAndCancelKeepsTheirFileAsync()
    {
        var path = NewTempPath();
        await File.WriteAllTextAsync(path, OPENED_TEXT);
        ScriptedDialogs dialogs = new() { ConfirmAnswer = false };
        try
        {
            await HeadlessShell.RunAsync(
                async (_, viewModel, _) =>
                {
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    var tab = viewModel.SelectedTab!;
                    await File.WriteAllTextAsync(path, THEIR_TEXT);
                    ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, TYPED_TEXT);

                    await viewModel.SaveCommand.ExecuteAsync(null);

                    Assert.Equal(ExpectedPrompt(MainWindowViewModel.CHANGED_OUTSIDE_FORMAT, path), Assert.Single(dialogs.Confirms));
                    Assert.Equal(THEIR_TEXT, await File.ReadAllTextAsync(path));
                    Assert.Equal(TYPED_TEXT + OPENED_TEXT, tab.GetContentForSave());

                    dialogs.ConfirmAnswer = true;
                    await viewModel.SaveCommand.ExecuteAsync(null);

                    Assert.Equal(TYPED_TEXT + OPENED_TEXT, await File.ReadAllTextAsync(path));
                },
                dialogs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Save_FileUnchangedOutside_WritesWithoutAskingAsync()
    {
        var path = NewTempPath();
        await File.WriteAllTextAsync(path, OPENED_TEXT);
        ScriptedDialogs dialogs = new();
        try
        {
            await HeadlessShell.RunAsync(
                async (_, viewModel, _) =>
                {
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    ((InMemoryDocument)viewModel.SelectedTab!.EditorDocument).InsertText(0, 0, TYPED_TEXT);

                    await viewModel.SaveCommand.ExecuteAsync(null);

                    Assert.Empty(dialogs.Confirms);
                    Assert.Equal(TYPED_TEXT + OPENED_TEXT, await File.ReadAllTextAsync(path));
                },
                dialogs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Save_ReopenedFromTheBoardAfterAnOutsideChange_AsksAsync()
    {
        var path = NewTempPath();
        await File.WriteAllTextAsync(path, OPENED_TEXT);
        ScriptedDialogs dialogs = new() { ConfirmAnswer = false };
        try
        {
            await HeadlessShell.RunAsync(
                async (_, viewModel, _) =>
                {
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    var noteId = viewModel.SelectedTab!.Id;
                    await viewModel.CloseTabCommand.ExecuteAsync(null);
                    await File.WriteAllTextAsync(path, THEIR_TEXT);

                    await viewModel.OpenNoteAsync(noteId);
                    var tab = viewModel.SelectedTab!;
                    Assert.Equal(noteId, tab.Id);
                    ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, TYPED_TEXT);
                    await viewModel.SaveCommand.ExecuteAsync(null);

                    Assert.Equal(ExpectedPrompt(MainWindowViewModel.DIFFERS_ON_DISK_FORMAT, path), Assert.Single(dialogs.Confirms));
                    Assert.Equal(THEIR_TEXT, await File.ReadAllTextAsync(path));
                },
                dialogs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Save_ReopenedAfterDontSave_SaysTheFileMayHoldAnEarlierVersionAsync()
    {
        var path = NewTempPath();
        await File.WriteAllTextAsync(path, OPENED_TEXT);
        ScriptedDialogs dialogs = new() { SaveChangesAnswer = SaveChangesResult.Discard };
        try
        {
            await HeadlessShell.RunAsync(
                async (_, viewModel, _) =>
                {
                    // The edit reaches the row, not the file; nobody else touched the file.
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    var tab = viewModel.SelectedTab!;
                    var noteId = tab.Id;
                    ((InMemoryDocument)tab.EditorDocument).InsertText(0, 0, TYPED_TEXT);
                    await tab.FlushAsync();
                    await viewModel.CloseTabCommand.ExecuteAsync(null);

                    await viewModel.OpenNoteAsync(noteId);
                    await viewModel.SaveCommand.ExecuteAsync(null);

                    Assert.Equal(ExpectedPrompt(MainWindowViewModel.DIFFERS_ON_DISK_FORMAT, path), Assert.Single(dialogs.Confirms));
                    Assert.Equal(OPENED_TEXT, await File.ReadAllTextAsync(path));
                },
                dialogs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Save_ReopenedAndFileMatchesTheTab_WritesWithoutAskingAsync()
    {
        var path = NewTempPath();
        await File.WriteAllTextAsync(path, OPENED_TEXT);
        ScriptedDialogs dialogs = new();
        try
        {
            await HeadlessShell.RunAsync(
                async (_, viewModel, _) =>
                {
                    await viewModel.OpenFileIntoSelectedTabAsync(path);
                    var noteId = viewModel.SelectedTab!.Id;
                    await viewModel.CloseTabCommand.ExecuteAsync(null);
                    await File.WriteAllTextAsync(path, TYPED_TEXT + OPENED_TEXT);

                    await viewModel.OpenNoteAsync(noteId);
                    ((InMemoryDocument)viewModel.SelectedTab!.EditorDocument).InsertText(0, 0, TYPED_TEXT);
                    await viewModel.SaveCommand.ExecuteAsync(null);

                    Assert.Empty(dialogs.Confirms);
                    Assert.Equal(TYPED_TEXT + OPENED_TEXT, await File.ReadAllTextAsync(path));
                },
                dialogs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string ExpectedPrompt(string format, string path) =>
        string.Format(CultureInfo.CurrentCulture, format, Path.GetFileName(path));

    private static string NewTempPath() =>
        Path.Combine(Path.GetTempPath(), "notpad-external-change-" + Guid.NewGuid().ToString("N") + ".txt");
}
