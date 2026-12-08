using Avalonia.Platform.Storage;
using NotPad.Services;

namespace NotPad.Tests;

/// <summary>A dialog service that answers from a script and records what was asked, for folder and settings tests.</summary>
internal sealed class ScriptedDialogs : IDialogService
{
    public IDialogService OwnedBy(object viewModel) => this;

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

    /// <summary>The answer to every Save / Don't save / Cancel prompt; Cancel by default.</summary>
    public SaveChangesResult SaveChangesAnswer { get; set; } = SaveChangesResult.Cancel;

    public List<string> SaveChangesPrompts { get; } = [];

    public Task<SaveChangesResult> AskSaveChangesAsync(string displayName)
    {
        SaveChangesPrompts.Add(displayName);
        return Task.FromResult(SaveChangesAnswer);
    }

    public Task<string?> OpenFolderAsync(string title) => Task.FromResult(FolderAnswer);

    /// <summary>The files every open-file picker answers with; none (cancel) by default.</summary>
    public IReadOnlyList<string> OpenFilesAnswer { get; set; } = [];

    public Task<IReadOnlyList<string>> OpenFilesAsync(string title, bool allowMultiple, IReadOnlyList<FilePickerFileType> filters) =>
        Task.FromResult(OpenFilesAnswer);

    /// <summary>The path every Save as picker answers with; null (cancel) by default.</summary>
    public string? SaveFileAnswer { get; set; }

    public Task<string?> SaveFileAsync(string title, string suggestedFileName, string defaultExtension, IReadOnlyList<FilePickerFileType> filters) =>
        Task.FromResult(SaveFileAnswer);
}