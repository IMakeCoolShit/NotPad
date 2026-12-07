using Avalonia.Platform.Storage;

namespace NotPad.Services;

/// <summary>What the user chose when asked about a modified linked file.</summary>
/// <remarks>
/// Only for notes bound to a disk file: the note itself is a database row and is never unsaved.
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
/// ViewModels never construct a <c>Window</c>; they ask this. The owner is read through a
/// <c>Func&lt;Window?&gt;</c> at call time, and with no window yet (startup) the dialogs degrade to no-ops
/// instead of throwing.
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

    /// <summary>
    /// The same dialogs owned by the window showing <paramref name="viewModel"/> while it is open, so a side window's
    /// questions appear over it rather than over the shell; the usual owner before it opens and once it has closed.
    /// </summary>
    public IDialogService OwnedBy(object viewModel);

    /// <summary>Shows the platform save-file picker. Returns null when cancelled.</summary>
    public Task<string?> SaveFileAsync(
        string title,
        string suggestedFileName,
        string defaultExtension,
        IReadOnlyList<FilePickerFileType> filters);
}
