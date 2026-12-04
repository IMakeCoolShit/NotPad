using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    private const string UNTITLED_FILE_EXTENSION = ".txt";

    private const string OVERWRITE_CHANGED_FILE_TEXT = "Overwrite";

    private const string CHANGED_FILE_TITLE = "File changed on disk";

    /// <summary>Formatted with the file name: the tab read or wrote the file, so a difference is another editor's.</summary>
    internal const string CHANGED_OUTSIDE_FORMAT =
        "{0} has been changed outside NotPad since it was opened or saved here. Overwrite it with this tab's text?";

    /// <summary>Formatted with the file name: the tab came from the store, so the file may be another editor's or just older.</summary>
    internal const string DIFFERS_ON_DISK_FORMAT =
        "{0} on disk differs from this tab's text. It may have been changed outside NotPad, or hold an earlier version. "
        + "Overwrite it with this tab's text?";

    [RelayCommand]
    private Task OpenFileAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var paths = await Dialogs.OpenFilesAsync("Open file", allowMultiple: true, FilePickerFilters.TextFiles);
            if (paths.Count == 0)
            {
                return;
            }

            foreach (var path in paths)
            {
                await OpenPathAsync(path, CancellationToken.None);
            }

            await PersistTabOrderAsync(CancellationToken.None);
            await RefreshNotesAsync(CancellationToken.None);
        },
        nameof(OpenFileAsync));

    [RelayCommand]
    private Task SaveAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab == null)
            {
                return;
            }

            if (tab.IsHugeFile)
            {
                // A huge-file tab writes its edits back to the same file, itself.
                if (tab.HugeFile != null)
                {
                    await tab.HugeFile.SaveAsync();
                }

                return;
            }

            if (tab.LinkedFilePath == null)
            {
                await SaveTabAsAsync(tab, CancellationToken.None);
                return;
            }

            await WriteTabToFileAsync(tab, tab.LinkedFilePath, CancellationToken.None);
        },
        nameof(SaveAsync));

    [RelayCommand]
    private Task SaveAsAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab != null)
            {
                await SaveTabAsAsync(tab, CancellationToken.None);
            }
        },
        nameof(SaveAsAsync));

    /// <summary>Handles the path the process was launched with, whatever kind of file it is.</summary>
    /// <remarks>
    /// An attachment (the installers register <c>.nxrec</c>) is imported onto the selected note, never read as text.
    /// The note has to exist first, so an empty board gets an untitled one.
    /// </remarks>
    private async Task OpenStartupPathAsync(string path, CancellationToken cancellationToken)
    {
        var extension = Path.GetExtension(path);

        if (!AppConstants.AllowedAttachmentExtensions.Contains(extension))
        {
            await OpenPathAsync(path, cancellationToken);
            return;
        }

        if (SelectedTab == null && VisibleTabs.Count > 0)
        {
            SelectedTab = VisibleTabs[0];
        }

        // A folder whose tabs are all hidden still gets a note for the attachment, rather than dropping it.
        if (SelectedTab == null)
        {
            ActivateTab(AddTab(await CreateNoteInScopeAsync(cancellationToken)));
        }

        var targetTab = SelectedTab;
        if (targetTab == null)
        {
            return;
        }

        try
        {
            var attachment = await Attachments.ImportStartupFileAsync(targetTab.Id, path, cancellationToken);
            if (attachment != null)
            {
                await OpenViewerAsync([attachment], attachment.Id);
            }
        }
        catch (Exception exception) when (exception
            is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Log.Error($"MainWindow - Startup attachment could not be imported. File={Path.GetFileName(path)}", exception);
            await Dialogs.ShowErrorAsync(
                "Could not open file",
                $"{Path.GetFileName(path)} was not opened. {Describe(exception)}");
        }
    }

    /// <summary>Opens a text file, reattaching to the note that already owns it when there is one.</summary>
    /// <remarks>
    /// The path is resolved first and every comparison uses the resolved form: a tab's stored path is absolute, and a
    /// missed relative match would bind two notes to one file, each saving over the other. Reopening a file reattaches
    /// to its existing note, so its attachments stay with it.
    /// </remarks>
    private async Task OpenPathAsync(string path, CancellationToken cancellationToken)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception
            is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            Log.Error($"MainWindow - Path could not be resolved. File={Path.GetFileName(path)}", exception);
            await Dialogs.ShowErrorAsync("Could not open file", $"That path could not be resolved. {Describe(exception)}");
            return;
        }

        if (FindTabByLinkedPath(fullPath) is { } open)
        {
            ActivateTab(open);
            return;
        }

        try
        {
            var existing = await _notes.FindByLinkedPathAsync(fullPath, cancellationToken);
            if (existing == null && await FindSyncMappedNoteAsync(fullPath, cancellationToken) is { } mapped)
            {
                // Sync's mirror of a note: open that note. A second note bound to the file would let sync delete it.
                await OpenNoteCoreAsync(mapped, cancellationToken);
                return;
            }

            Note note;
            if (existing == null)
            {
                note = await _notes.CreateFromFileAsync(fullPath, cancellationToken);
                note.FolderId = await FileInScopeAsync(note.Id, cancellationToken) ?? note.FolderId;
            }
            else
            {
                // Marked open only once the reload worked, so a failed reload leaves no open row without a tab. Open,
                // the tab's folder is re-read like every other tab's, and the tab comes back at the next start.
                note = await _notes.ReloadFromFileAsync(existing.Id, fullPath, cancellationToken);
                await _notes.ReopenTabAsync(existing.Id, cancellationToken);
            }

            // The note's text was just read from the file, so that is the file's baseline.
            var tab = AddTab(note);
            tab.MarkFileBaselineKnown();
            ActivateTab(tab);
            await PersistTabOrderAsync(cancellationToken);
        }
        catch (Exception exception) when (exception
            is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            // A locked or vanished file is a normal outcome; the rest of a multi-select still opens.
            Log.Error($"MainWindow - File could not be opened. File={Path.GetFileName(fullPath)}", exception);
            await Dialogs.ShowErrorAsync("Could not open file", $"{Path.GetFileName(fullPath)} was not opened. {Describe(exception)}");
        }
    }

    /// <summary>The note whose sync-folder mirror <paramref name="fullPath"/> is, or null (also when sync is not attached).</summary>
    private Task<Guid?> FindSyncMappedNoteAsync(string fullPath, CancellationToken cancellationToken) =>
        _sync?.FindMappedNoteAsync(fullPath, cancellationToken) ?? Task.FromResult<Guid?>(null);

    private async Task SaveTabAsAsync(NoteTabViewModel tab, CancellationToken cancellationToken)
    {
        var suggested = FileNameSanitizer.ToSafeFileName(
            tab.Title,
            Path.GetExtension(tab.LinkedFilePath ?? string.Empty) is { Length: > 0 } extension
                ? extension
                : UNTITLED_FILE_EXTENSION);

        var path = await Dialogs.SaveFileAsync("Save as", suggested, UNTITLED_FILE_EXTENSION, FilePickerFilters.TextFiles);
        if (path == null)
        {
            return;
        }

        // Two notes bound to one file would each save over the other, and sync could delete a mirror it lost.
        var fullPath = Path.GetFullPath(path);
        if (await IsFileOwnedByAnotherNoteAsync(tab.Id, fullPath, cancellationToken))
        {
            await Dialogs.ShowErrorAsync(
                "Could not save file",
                $"{Path.GetFileName(fullPath)} already belongs to another note. Open that note, or save under a different name.");
            return;
        }

        await WriteTabToFileAsync(tab, fullPath, cancellationToken);
    }

    /// <summary>Whether a note other than <paramref name="noteId"/> is bound to, or sync-mirrored as, <paramref name="fullPath"/>.</summary>
    private async Task<bool> IsFileOwnedByAnotherNoteAsync(Guid noteId, string fullPath, CancellationToken cancellationToken)
    {
        if (FindTabByLinkedPath(fullPath) is { } open && open.Id != noteId)
        {
            return true;
        }

        if (await _notes.FindByLinkedPathAsync(fullPath, cancellationToken) is { } bound && bound.Id != noteId)
        {
            return true;
        }

        return await FindSyncMappedNoteAsync(fullPath, cancellationToken) is { } mapped && mapped != noteId;
    }

    /// <summary>Writes the buffer to disk and brings the tab and the board back into agreement.</summary>
    /// <remarks><c>SaveToFileAsync</c> renames the note to the file's name, so the tab header and the board follow.</remarks>
    /// <returns>False when the user chose not to overwrite a file changed outside the app; nothing was written.</returns>
    private async Task<bool> WriteTabToFileAsync(NoteTabViewModel tab, string path, CancellationToken cancellationToken)
    {
        // The tab shows what it last read or wrote; another editor's save since then would be overwritten unseen.
        if (string.Equals(path, tab.LinkedFilePath, LinkedPathComparison)
            && await tab.IsFileChangedOnDiskAsync(path, cancellationToken)
            && !await Dialogs.ConfirmAsync(
                CHANGED_FILE_TITLE,
                string.Format(
                    CultureInfo.CurrentCulture,
                    tab.IsFileBaselineKnown ? CHANGED_OUTSIDE_FORMAT : DIFFERS_ON_DISK_FORMAT,
                    Path.GetFileName(path)),
                OVERWRITE_CHANGED_FILE_TEXT,
                destructive: true))
        {
            return false;
        }

        var encoding = tab.ResolveEncoding();
        var writtenContentHash = tab.ComputeContentHash();
        if (tab.IsFileBacked)
        {
            await _notes.SaveStreamedToFileAsync(tab.Id, path, tab.WriteContentTo, encoding, cancellationToken);
        }
        else
        {
            // Text and functions read at the same instant: the row takes both, so it never holds the new text with
            // functions encoded for the old one. The file gets the text only.
            await _notes.SaveToFileAsync(tab.Id, path, tab.GetContentForSave(), tab.EncodeLineFunctions(), encoding, cancellationToken);
        }
        await tab.MarkFileSavedAsync(path, encoding, writtenContentHash, cancellationToken);

        StatusBar.ShowTransientMessage($"Saved {Path.GetFileName(path)}");
        await RefreshNotesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// A file dropped onto, or browsed from, a fresh empty note: the note takes the file over. A note with text or a
    /// file of its own opens the file in a new tab instead.
    /// </summary>
    public Task OpenFileIntoSelectedTabAsync(string path) => ExecuteGuardedAsync(
        async () =>
        {
            var fullPath = Path.GetFullPath(path);

            // A file too large for the ordinary editor is never adopted; it opens as its own huge-file tab. A file another
            // note owns, open or closed, reopens that note: two notes bound to one file would save over each other.
            var tab = SelectedTab;
            if (IsHugeLinkedFile(fullPath) || tab == null || tab.LinkedFilePath != null || tab.ContentLength > 0 || tab.IsStreaming
                || await IsFileOwnedByAnotherNoteAsync(tab.Id, fullPath, CancellationToken.None))
            {
                await OpenPathAsync(path, CancellationToken.None);
                return;
            }

            // Adopted before the language is set: that write stamps the row again, and the tab must end on that stamp.
            var note = await _notes.ReloadFromFileAsync(tab.Id, fullPath, CancellationToken.None);
            await tab.AdoptFileAsync(note, CancellationToken.None);
            await tab.ApplyLanguageAsync(_languages.ResolveByPath(fullPath), CancellationToken.None);
            await RefreshNotesAsync(CancellationToken.None);
            StatusBar.ShowTransientMessage($"Opened {Path.GetFileName(fullPath)} in this note");
        },
        nameof(OpenFileIntoSelectedTabAsync));

    /// <summary>The drop zone's Browse button.</summary>
    [RelayCommand]
    private Task BrowseFileIntoSelectedTabAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var paths = await Dialogs.OpenFilesAsync("Open file in this note", allowMultiple: false, FilePickerFilters.TextFiles);
            if (paths.Count > 0)
            {
                await OpenFileIntoSelectedTabAsync(paths[0]);
            }
        },
        nameof(BrowseFileIntoSelectedTabAsync));
}
