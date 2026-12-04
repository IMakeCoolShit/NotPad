using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Models;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    private const string UNTITLED_FILE_EXTENSION = ".txt";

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
    /// <para>
    /// <b>An attachment is not text.</b> Both installers register <c>.nxrec</c>, so double-clicking
    /// a recording in Explorer or a file manager is a normal, expected gesture — and it used to
    /// read up to sixty-four megabytes of JPEG frame data through a UTF-8 <c>StreamReader</c> and
    /// persist the mojibake as a note. That is the one place where an ordinary action wrote garbage
    /// into the store this product exists to protect.
    /// </para>
    /// <para>
    /// The note has to exist before an attachment can hang off it, so an empty board gets the
    /// untitled note it would have got anyway.
    /// </para>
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
    /// <para>
    /// <b>The path is resolved first, and every comparison uses the resolved form.</b> A tab's
    /// stored path is always absolute; the argument is whatever was passed in. Launching
    /// <c>notpad notes.txt</c> from the folder holding an already-open <c>C:\work\notes.txt</c>
    /// used to miss the match, create a second note bound to the same file, and then let Ctrl+S in
    /// either tab silently overwrite the other's work — in the user's own file, outside the
    /// application's storage, while the losing tab reported itself as saved.
    /// </para>
    /// <para>
    /// <b>Reopening a file reattaches to its note rather than forking one.</b> Opening
    /// <c>crash.log</c>, attaching three screenshots, closing the tab and opening it again next
    /// week used to produce a brand-new row, with the evidence on a note the user was no longer
    /// looking at.
    /// </para>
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

        foreach (var tab in OpenTabs)
        {
            if (string.Equals(tab.LinkedFilePath, fullPath, StringComparison.OrdinalIgnoreCase))
            {
                ActivateTab(tab);
                return;
            }
        }

        try
        {
            var existing = await _notes.FindByLinkedPathAsync(fullPath, cancellationToken);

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

            ActivateTab(AddTab(note));
            await PersistTabOrderAsync(cancellationToken);
        }
        catch (Exception exception) when (exception
            is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            // A file that cannot be opened is a normal outcome — it may be locked, gone, or a
            // gigabyte of log. The rest of the multi-select still opens.
            Log.Error($"MainWindow - File could not be opened. File={Path.GetFileName(fullPath)}", exception);
            await Dialogs.ShowErrorAsync("Could not open file", $"{Path.GetFileName(fullPath)} was not opened. {Describe(exception)}");
        }
    }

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

        await WriteTabToFileAsync(tab, path, cancellationToken);
    }

    /// <summary>Writes the buffer to disk and brings the tab and the board back into agreement.</summary>
    /// <remarks>
    /// <c>SaveToFileAsync</c> renames the note to the file's name, so the tab header and the side
    /// panel both have to follow. Without this the tab strip kept reading "Untitled" while the
    /// database — and therefore the next launch — said <c>bug-123.txt</c>, and a rename straight
    /// afterwards prompted with the stale title.
    /// </remarks>
    private async Task WriteTabToFileAsync(NoteTabViewModel tab, string path, CancellationToken cancellationToken)
    {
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
    }

    /// <summary>
    /// A file dropped onto, or browsed from, a fresh empty note: the note takes the file over
    /// instead of a new tab opening. A note with text or a link of its own gets the ordinary
    /// open-in-a-new-tab behaviour.
    /// </summary>
    public Task OpenFileIntoSelectedTabAsync(string path) => ExecuteGuardedAsync(
        async () =>
        {
            var fullPath = Path.GetFullPath(path);

            // A file too large for the ordinary editor never gets adopted into the current note; it
            // opens as its own huge-file tab (a real note) through the normal open path.
            var tab = SelectedTab;
            if (IsHugeLinkedFile(fullPath) || tab == null || tab.LinkedFilePath != null || tab.ContentLength > 0 || tab.IsStreaming)
            {
                await OpenPathAsync(path, CancellationToken.None);
                return;
            }
            foreach (var other in OpenTabs)
            {
                if (string.Equals(other.LinkedFilePath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    ActivateTab(other);
                    return;
                }
            }

            var note = await _notes.ReloadFromFileAsync(tab.Id, fullPath, CancellationToken.None);
            await tab.ApplyLanguageAsync(_languages.ResolveByPath(fullPath), CancellationToken.None);
            await tab.AdoptFileAsync(note, CancellationToken.None);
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
