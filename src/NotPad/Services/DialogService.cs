using Avalonia.Controls;
using Avalonia.Platform.Storage;
using NotPad.Core;
using NotPad.Views.Dialogs;

namespace NotPad.Services;

/// <summary>Owner-modal dialogs and the platform file pickers.</summary>
/// <remarks>
/// The owner is resolved at call time through <paramref name="ownerProvider"/>, because services exist before
/// any window. With no owner (startup failure, shutdown) every method degrades to the answer that changes
/// nothing (false, null, <see cref="SaveChangesResult.Cancel"/>) instead of throwing.
/// </remarks>
/// <param name="ownerProvider">The usual owner: the shell.</param>
/// <param name="log">Where suppressed dialogs are reported.</param>
/// <param name="findWindowShowing">The open window whose DataContext is a given ViewModel, for <see cref="OwnedBy"/>.</param>
internal sealed class DialogService(Func<Window?> ownerProvider, ILogSink log, Func<object, Window?>? findWindowShowing = null)
    : IDialogService
{
    /// <summary>The owner window, or null when there is none or it has already closed.</summary>
    /// <remarks>
    /// A command that fails while its window is closing (a shutdown, a test tearing its window down)
    /// still reports the failure. Showing a modal over a closed owner throws, so that counts as no owner.
    /// </remarks>
    private Window? OpenOwner()
    {
        var owner = ownerProvider();
        return owner?.PlatformImpl == null ? null : owner;
    }

    public IDialogService OwnedBy(object viewModel) =>
        new DialogService(
            () => findWindowShowing?.Invoke(viewModel) is { PlatformImpl: not null } owner ? owner : OpenOwner(),
            log,
            findWindowShowing);

    public async Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmText = DialogButtons.OK,
        string cancelText = DialogButtons.CANCEL,
        bool destructive = false)
    {
        var owner = OpenOwner();
        if (owner == null)
        {
            log.Warn($"DialogService - Confirm suppressed because there is no owner window. Title={title}");
            return false;
        }

        ConfirmDialog dialog = new(title, message, confirmText, cancelText, destructive);
        return await dialog.ShowDialog<bool>(owner);
    }

    public async Task ShowErrorAsync(string title, string message, string? details = null)
    {
        var owner = OpenOwner();
        if (owner == null)
        {
            // The log is the only remaining channel, and losing the message entirely would make
            // a startup failure look like the app simply doing nothing.
            log.Error($"DialogService - Error suppressed because there is no owner window. Title={title} Message={message}");
            return;
        }

        ErrorDialog dialog = new(title, message, details);
        await dialog.ShowDialog(owner);
    }

    public async Task<string?> PromptTextAsync(string title, string message, string initialValue)
    {
        var owner = OpenOwner();
        if (owner == null)
        {
            return null;
        }

        TextPromptDialog dialog = new(title, message, initialValue);
        return await dialog.ShowDialog<string?>(owner);
    }

    public async Task<SaveChangesResult> AskSaveChangesAsync(string displayName)
    {
        var owner = OpenOwner();
        if (owner == null)
        {
            return SaveChangesResult.Cancel;
        }

        SaveChangesDialog dialog = new(displayName);
        return await dialog.ShowDialog<SaveChangesResult>(owner);
    }

    public async Task<string?> OpenFolderAsync(string title)
    {
        var storage = OpenOwner()?.StorageProvider;
        if (storage == null || !storage.CanPickFolder)
        {
            log.Warn("DialogService - Folder picker is unavailable in this session.");
            return null;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
    }

    public async Task<IReadOnlyList<string>> OpenFilesAsync(
        string title,
        bool allowMultiple,
        IReadOnlyList<FilePickerFileType> filters)
    {
        var storage = OpenOwner()?.StorageProvider;
        if (storage == null || !storage.CanOpen)
        {
            log.Warn("DialogService - Open-file picker is unavailable in this session.");
            return [];
        }

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = allowMultiple,
            FileTypeFilter = filters
        });

        List<string> paths = [];
        var skipped = 0;

        foreach (var file in files)
        {
            // A picked item can live somewhere with no local path at all — a phone over MTP, a
            // cloud provider shim. Everything downstream works on real paths, so those are
            // skipped rather than turned into a path that does not open.
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
            {
                paths.Add(path);
            }
            else
            {
                skipped++;
                log.Warn($"DialogService - Picked file has no local path and was skipped. Name={file.Name}");
            }
        }

        if (skipped > 0)
        {
            // Silence here is indistinguishable from pressing Escape, so the user is left believing
            // they cancelled something they actually asked for.
            await ShowErrorAsync(
                "Those files cannot be opened from there",
                skipped == paths.Count + skipped
                    ? "Nothing you picked is on a local drive. Copy it to a folder on this computer first."
                    : "Some of what you picked is not on a local drive and was skipped. Copy it to a folder on this computer first.");
        }

        return paths;
    }

    public async Task<string?> SaveFileAsync(
        string title,
        string suggestedFileName,
        string defaultExtension,
        IReadOnlyList<FilePickerFileType> filters)
    {
        var storage = OpenOwner()?.StorageProvider;
        if (storage == null || !storage.CanSave)
        {
            log.Warn("DialogService - Save-file picker is unavailable in this session.");
            return null;
        }

        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title,
            SuggestedFileName = suggestedFileName,
            DefaultExtension = defaultExtension,
            FileTypeChoices = filters,
            ShowOverwritePrompt = true
        });

        if (file == null)
        {
            return null;
        }

        var path = file.TryGetLocalPath();
        if (string.IsNullOrEmpty(path))
        {
            // Returning null alone is how a cancel is reported, so without this the user pressed
            // Save, nothing happened, and the tab went on showing unsaved changes with no reason
            // given for either.
            log.Warn($"DialogService - Save target has no local path. Name={file.Name}");

            await ShowErrorAsync(
                "Cannot save to that location",
                $"{file.Name} is not on a local drive. Save to a folder on this computer instead.");

            return null;
        }

        return path;
    }
}
