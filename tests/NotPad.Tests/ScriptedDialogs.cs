using Avalonia.Platform.Storage;
using NotPad.Services;

namespace NotPad.Tests;

/// <summary>A dialog service that answers from a script and records what was asked, for folder and settings tests.</summary>
internal sealed class ScriptedDialogs : IDialogService
{
    /// <summary>Answers for successive prompts; an empty queue answers null (cancel).</summary>
    public Queue<string?> PromptAnswers { get; } = new();

    public List<(string Title, string Message, string Initial)> Prompts { get; } = [];

    public List<string> Confirms { get; } = [];

    public bool ConfirmAnswer { get; set; }

    public string? FolderAnswer { get; set; }

    public List<string> Errors { get; } = [];

    public Task<bool> ConfirmAsync(string title, string message, string confirmText = DialogButtons.OK, string cancelText = DialogButtons.CANCEL, bool destructive = false)
    {
        Confirms.Add(message);
        return Task.FromResult(ConfirmAnswer);
    }

    public Task ShowErrorAsync(string title, string message, string? details = null)
    {
        Errors.Add(message);
        return Task.CompletedTask;
    }

    public Task<string?> PromptTextAsync(string title, string message, string initialValue)
    {
        Prompts.Add((title, message, initialValue));
        return Task.FromResult(PromptAnswers.Count > 0 ? PromptAnswers.Dequeue() : null);
    }

    public Task<SaveChangesResult> AskSaveChangesAsync(string displayName) => Task.FromResult(SaveChangesResult.Cancel);

    public Task<string?> OpenFolderAsync(string title) => Task.FromResult(FolderAnswer);

    public Task<IReadOnlyList<string>> OpenFilesAsync(string title, bool allowMultiple, IReadOnlyList<FilePickerFileType> filters) =>
        Task.FromResult<IReadOnlyList<string>>([]);

    public Task<string?> SaveFileAsync(string title, string suggestedFileName, string defaultExtension, IReadOnlyList<FilePickerFileType> filters) =>
        Task.FromResult<string?>(null);
}