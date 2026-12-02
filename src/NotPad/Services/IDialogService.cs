using Avalonia.Platform.Storage;

namespace NotPad.Services;

/// <summary>What the user chose when asked about a modified linked file.</summary>
/// <remarks>
/// <para>
/// This exists only for notes bound to a disk file. A note itself is never unsaved — it is a
/// database row from the moment it is created — so the classic three-button prompt applies
/// solely to the copy of the buffer that lives outside the application.
/// </para>
/// </remarks>
internal enum SaveChangesResult
{
    /// <summary>Write the buffer to the linked file, then continue.</summary>
    Save,

    /// <summary>Leave the file alone and continue. The note keeps its content regardless.</summary>
    Discard,

    /// <summary>Abandon whatever was being done. Nothing is written and nothing is closed.</summary>
    Cancel
}

/// <summary>Every modal interaction in the application, behind one seam.</summary>
/// <remarks>
/// <para>
/// ViewModels never construct a <c>Window</c>. They ask this. That is what keeps a command body
/// free of view types and lets the whole decision flow be read without opening a single
/// <c>.axaml</c> file.
/// </para>
/// <para>
/// The implementation holds a <c>Func&lt;Window?&gt;</c> owner provider rather than a captured
/// window, so it keeps working if the main window is ever replaced, and it degrades to a no-op
/// rather than throwing when there is no window yet — which is the state during startup, where
/// a failed migration still has to report itself.
/// </para>
/// </remarks>
internal interface IDialogService
{
    /// <summary>Asks a yes/no question. Returns false when the user cancels or there is no owner.</summary>
    public Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmText = DialogButtons.OK,
        string cancelText = DialogButtons.CANCEL,
        bool destructive = false);

    /// <summary>Reports a failure. <paramref name="details"/> goes into a collapsed expander.</summary>
    public Task ShowErrorAsync(string title, string message, string? details = null);

    /// <summary>Asks for one line of text. Returns null when the user cancels.</summary>
    public Task<string?> PromptTextAsync(string title, string message, string initialValue);

    /// <summary>The three-way Save / Discard / Cancel prompt for a modified linked file.</summary>
    public Task<SaveChangesResult> AskSaveChangesAsync(string displayName);

    /// <summary>Shows the platform open-file picker. Returns an empty list when cancelled.</summary>
    /// <summary>A folder picker. Null when cancelled or unavailable.</summary>
    public Task<string?> OpenFolderAsync(string title);

    public Task<IReadOnlyList<string>> OpenFilesAsync(
        string title,
        bool allowMultiple,
        IReadOnlyList<FilePickerFileType> filters);

    /// <summary>Shows the platform save-file picker. Returns null when cancelled.</summary>
    public Task<string?> SaveFileAsync(
        string title,
        string suggestedFileName,
        string defaultExtension,
        IReadOnlyList<FilePickerFileType> filters);
}
