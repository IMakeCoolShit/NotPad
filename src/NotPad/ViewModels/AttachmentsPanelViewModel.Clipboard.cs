using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Core.Storage;

namespace NotPad.ViewModels;

internal sealed partial class AttachmentsPanelViewModel
{
    public Task CopyAttachmentAsync(Guid attachmentId) => ExecuteGuardedAsync(
        async () =>
        {
            var ids = ResolveTargets(attachmentId).Select(item => item.Id).ToHashSet();
            var models = _models.Where(model => ids.Contains(model.Id)).ToList();
            if (models.Count > 0)
            {
                await CopyToClipboardAsync(models);
            }
        },
        nameof(CopyAttachmentAsync));

    /// <summary>The display names a drag from <paramref name="attachmentId"/> should carry.</summary>
    public IReadOnlyList<string> ResolveDragNames(Guid attachmentId) =>
        ResolveTargets(attachmentId).Select(item => item.DisplayName).ToList();

    /// <summary>Puts every attachment on the note on the clipboard as files, in one go.</summary>
    [RelayCommand]
    private Task CopyAllAttachmentsAsync() => ExecuteGuardedAsync(
        () => CopyToClipboardAsync(_models.ToList()),
        nameof(CopyAllAttachmentsAsync));

    /// <summary>
    /// Stages the files under their display names in <c>tmp/clipboard/</c>, then hands the staged
    /// copies to the clipboard.
    /// </summary>
    /// <remarks>Stored names are GUIDs, so what is pasted is a copy under the display name. <c>tmp/</c> is emptied on every start.</remarks>
    private async Task CopyToClipboardAsync(IReadOnlyList<Attachment> models)
    {
        if (models.Count == 0)
        {
            _statusBar.ShowTransientMessage("There is nothing to copy.");
            return;
        }

        if (!_clipboard.IsAvailable)
        {
            _statusBar.ShowTransientMessage("This session has no clipboard, so nothing can be copied.");
            return;
        }

        var stagingDirectory = Path.Combine(_paths.TempDirectory, AppConstants.CLIPBOARD_STAGING_DIRECTORY_NAME);
        var staged = await Task.Run(() => StageCopies(models, stagingDirectory));

        if (staged.Count == 0)
        {
            _statusBar.ShowTransientMessage("None of those files are on disk any more.");
            return;
        }

        var copied = await _clipboard.SetFilesAsync(staged);
        _statusBar.ShowTransientMessage(copied
            ? string.Create(CultureInfo.InvariantCulture, $"Copied {staged.Count} file(s) to the clipboard. Paste them into any folder.")
            : "The clipboard refused the files.");
    }

    /// <summary>
    /// Names for the clipboard without duplicating bytes: a linked attachment goes on as its own
    /// original path, and a stored one gets a hard link under its display name, which is the
    /// same file with a second name and costs nothing. A copy is the last resort for a filesystem
    /// that cannot link. The staging folder is emptied first, so it never holds more than the
    /// most recent copy.
    /// </summary>
    private List<string> StageCopies(IReadOnlyList<Attachment> models, string stagingDirectory)
    {
        Directory.CreateDirectory(stagingDirectory);
        ClearStaging(stagingDirectory);

        List<string> staged = [];
        HashSet<string> taken = new(StringComparer.OrdinalIgnoreCase);

        foreach (var model in models)
        {
            var source = AttachmentLocator.GetPath(_fileStore, model);
            if (!File.Exists(source))
            {
                Log.Warn($"AttachmentsPanel - Copy skipped a missing file. AttachmentId={model.Id}");
                continue;
            }

            if (model.LinkedPath != null)
            {
                // Already has its real name where it lives; nothing to stage.
                staged.Add(source);
                continue;
            }

            var extension = Path.GetExtension(model.FileName);
            var safeName = FileNameSanitizer.ToSafeAttachmentFileName(model.DisplayName, extension);
            var candidate = safeName;
            var suffix = 1;
            while (!taken.Add(candidate))
            {
                suffix++;
                candidate = Path.GetFileNameWithoutExtension(safeName) + " (" + suffix.ToString(CultureInfo.InvariantCulture) + ")" + extension;
            }

            var target = Path.Combine(stagingDirectory, candidate);
            if (!HardLink.TryCreate(source, target))
            {
                File.Copy(source, target, overwrite: true);
            }

            staged.Add(target);
        }

        return staged;
    }

    private void ClearStaging(string stagingDirectory)
    {
        foreach (var stale in Directory.EnumerateFiles(stagingDirectory))
        {
            try
            {
                File.Delete(stale);
            }
            catch (IOException)
            {
                // Still held by whatever pasted it last; the next start sweeps tmp/ anyway.
            }
            catch (UnauthorizedAccessException)
            {
                // As above.
            }
        }
    }
}
