using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class AttachmentsPanelViewModel
{
    private const string PASTED_NAME_PREFIX = "Pasted";

    /// <summary>
    /// Names an image pasted into a note this panel does not show, whose tiles it cannot number from. No colons:
    /// they are illegal in a file name.
    /// </summary>
    private const string PASTED_TIME_FORMAT = "yyyy-MM-dd HHmmss";

    [RelayCommand]
    private Task ImportFilesAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var noteId = NoteId;
            if (noteId == null)
            {
                return;
            }

            var paths = await Dialogs.OpenFilesAsync(
                "Import files",
                allowMultiple: true,
                FilePickerFilters.AttachmentFiles);

            await ImportPathsAsync(noteId.Value, paths);
        },
        nameof(ImportFilesAsync));

    /// <summary>Links files dropped onto the panel from a file manager, in place.</summary>
    public Task ImportDroppedPathsAsync(IReadOnlyList<string> paths) => LinkDroppedPathsAsync(paths);

    /// <summary>
    /// Links files dragged onto the editor in place and returns their display names, so the
    /// editor can write a <c>[name]</c> for each. Nothing is copied: a drag is a link, a paste is
    /// a copy.
    /// </summary>
    public async Task<IReadOnlyList<string>> LinkDroppedPathsAsync(IReadOnlyList<string> paths)
    {
        List<string> names = [];

        await ExecuteGuardedAsync(
            async () =>
            {
                var noteId = NoteId;
                if (noteId == null)
                {
                    _statusBar.ShowStickyMessage("There is no note open to attach files to. Open or create one first.");
                    return;
                }

                foreach (var path in paths)
                {
                    try
                    {
                        var attachment = await _attachments.LinkFileAsync(noteId.Value, path, CancellationToken.None);
                        await AppendAndPreviewAsync(attachment, noteId.Value);
                        names.Add(attachment.DisplayName);
                    }
                    catch (Exception exception) when (exception
                        is InvalidOperationException or IOException or UnauthorizedAccessException
                        or ArgumentException or NotSupportedException)
                    {
                        Log.Error($"AttachmentsPanel - Link rejected. File={Path.GetFileName(path)}", exception);
                        await Dialogs.ShowErrorAsync("Link failed", $"{Path.GetFileName(path)} was not linked. {Describe(exception)}");
                    }
                }

                if (names.Count > 0)
                {
                    _statusBar.ShowTransientMessage(
                        string.Create(CultureInfo.InvariantCulture, $"Linked {names.Count} file(s) in place."));
                }
            },
            nameof(LinkDroppedPathsAsync));

        return names;
    }

    /// <summary>The one import loop behind the picker, the clipboard and a drop.</summary>
    private async Task ImportPathsAsync(Guid noteId, IReadOnlyList<string> paths)
    {
        if (paths.Count == 0)
        {
            return;
        }

        var imported = 0;
        foreach (var path in paths)
        {
            try
            {
                var attachment = await _attachments.ImportFileAsync(noteId, path, CancellationToken.None);
                await AppendAndPreviewAsync(attachment, noteId);
                imported++;
            }
            catch (Exception exception) when (exception
                is InvalidOperationException or IOException or UnauthorizedAccessException
                or ArgumentException or OverflowException or NotSupportedException)
            {
                // One bad file must not abandon the rest of the import. OverflowException is included
                // because a crafted header can reach arithmetic the parsers do not expect.
                Log.Error($"AttachmentsPanel - Import rejected. File={Path.GetFileName(path)}", exception);
                await Dialogs.ShowErrorAsync("Import failed", $"{Path.GetFileName(path)} was not imported. {Describe(exception)}");
            }
        }

        if (imported > 0)
        {
            _statusBar.ShowTransientMessage(
                string.Create(CultureInfo.InvariantCulture, $"Imported {imported} file(s)."));
        }
    }

    [RelayCommand]
    private Task PasteImageAsync() => ExecuteGuardedAsync(
        async () => await PasteAttachmentsFromClipboardAsync(),
        nameof(PasteImageAsync));

    /// <summary>
    /// Turns whatever is on the clipboard into attachment(s) on the current note and returns their display
    /// names, so a caller (the editor, quick capture) can insert <c>[name]</c> links. Files are linked in
    /// place; an image becomes a "Pasted" attachment. Shared by the Paste Image command and the editors.
    /// Returns an empty list when there is nothing to paste (a normal, non-error outcome).
    /// </summary>
    public Task<IReadOnlyList<string>> PasteAttachmentsFromClipboardAsync() =>
        NoteId is { } id ? PasteIntoShownNoteAsync(id, fromBox: false) : Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>As <see cref="PasteAttachmentsFromClipboardAsync()"/>, into <paramref name="noteId"/>, which may be another note.</summary>
    /// <remarks>
    /// The quick-note box pastes into whichever note the jot goes to. When that is not the note this panel shows, the
    /// tiles are left alone (they belong to another note), and an image is named with the time rather than a number
    /// worked out from this panel's tiles. Never a dialog: the box is often shown with the shell out of sight.
    /// </remarks>
    public Task<IReadOnlyList<string>> PasteAttachmentsFromClipboardAsync(Guid noteId) =>
        noteId == NoteId ? PasteIntoShownNoteAsync(noteId, fromBox: true) : PasteIntoOtherNoteAsync(noteId);

    /// <summary>The clipboard into the note this panel shows; from the quick-note box, a file that cannot be linked is only a status message.</summary>
    private async Task<IReadOnlyList<string>> PasteIntoShownNoteAsync(Guid noteId, bool fromBox)
    {
        if (!_clipboard.IsAvailable)
        {
            _statusBar.ShowTransientMessage("This session has no clipboard, so there is nothing to paste.");
            return [];
        }

        // Files first: a file manager copy carries both a file list and, for an image, a bitmap
        // preview, and the user meant the file. Pasted files are linked in place, like dragged ones.
        var files = await _clipboard.TryGetFilePathsAsync();
        if (files.Count > 0)
        {
            return fromBox ? await LinkQuietlyAsync(noteId, files) : await LinkDroppedPathsAsync(files);
        }

        var png = await _clipboard.TryGetImagePngAsync();
        if (png == null)
        {
            _statusBar.ShowTransientMessage("There is no image or file on the clipboard.");
            return [];
        }

        var attachment = await _attachments.AddImageAsync(
            noteId,
            BuildSequentialName(PASTED_NAME_PREFIX),
            png,
            CancellationToken.None);

        await AppendAndPreviewAsync(attachment, noteId);
        _statusBar.ShowTransientMessage("Image pasted from the clipboard.");
        return [attachment.DisplayName];
    }

    /// <summary>
    /// Gives <paramref name="noteId"/> its own copy of each attachment in <paramref name="attachmentIds"/> that belongs to
    /// another note, so <c>[name]</c> links in a jot sent there open there too. Returns the name each one has in that
    /// note, by attachment id; one that could not be copied is left out, and the status bar says why.
    /// </summary>
    /// <remarks>
    /// Links resolve against the note they are in. The quick-note box can send a jot to the Inbox or a picked note while
    /// the dragged tiles belong to the open note, so without a copy the links would point at nothing. The copy may be
    /// renamed (<c>Screenshot1 (2)</c>) so that its link cannot open an older attachment of the same name there.
    /// </remarks>
    public async Task<IReadOnlyDictionary<Guid, string>> CopyToNoteAsync(Guid noteId, IReadOnlyCollection<Guid> attachmentIds)
    {
        Dictionary<Guid, string> names = [];
        foreach (var attachmentId in attachmentIds)
        {
            try
            {
                var copy = await _attachments.CopyToNoteAsync(attachmentId, noteId, CancellationToken.None);
                names[attachmentId] = copy.DisplayName;
                if (copy.Id != attachmentId)
                {
                    Log.Info($"AttachmentsPanel - copied to note - AttachmentId={attachmentId} CopyId={copy.Id} NoteId={noteId}");
                    await AppendAndPreviewAsync(copy, noteId);
                }
            }
            catch (Exception exception) when (exception
                is InvalidOperationException or IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                // No dialog: this runs from the quick-note box, often with the shell out of sight.
                Log.Error($"AttachmentsPanel - Copy to note rejected. AttachmentId={attachmentId}", exception);
                _statusBar.ShowStickyMessage($"An attachment was not added to the note. {Describe(exception)}");
            }
        }

        return names;
    }

    /// <summary>The clipboard into a note this panel is not showing: files linked in place, an image stored, no tiles touched.</summary>
    private async Task<IReadOnlyList<string>> PasteIntoOtherNoteAsync(Guid noteId)
    {
        if (!_clipboard.IsAvailable)
        {
            _statusBar.ShowTransientMessage("This session has no clipboard, so there is nothing to paste.");
            return [];
        }

        var files = await _clipboard.TryGetFilePathsAsync();
        if (files.Count > 0)
        {
            return await LinkQuietlyAsync(noteId, files);
        }

        var png = await _clipboard.TryGetImagePngAsync();
        if (png == null)
        {
            _statusBar.ShowTransientMessage("There is no image or file on the clipboard.");
            return [];
        }

        var name = PASTED_NAME_PREFIX + " " + DateTime.Now.ToString(PASTED_TIME_FORMAT, CultureInfo.InvariantCulture);
        var attachment = await _attachments.AddImageAsync(noteId, name, png, CancellationToken.None);
        Log.Info($"AttachmentsPanel - Image pasted into another note. NoteId={noteId}");
        await NotifyBoardAsync(noteId);
        return [attachment.DisplayName];
    }

    /// <summary>Links pasted files to <paramref name="noteId"/> in place for the quick-note box: a failure is a status message, never a dialog.</summary>
    private async Task<IReadOnlyList<string>> LinkQuietlyAsync(Guid noteId, IReadOnlyList<string> files)
    {
        List<string> names = [];
        foreach (var path in files)
        {
            try
            {
                var linked = await _attachments.LinkFileAsync(noteId, path, CancellationToken.None);
                await AppendAndPreviewAsync(linked, noteId);
                names.Add(linked.DisplayName);
            }
            catch (Exception exception) when (exception
                is InvalidOperationException or IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                // No dialog: this runs from the quick-note box, often with the shell out of sight.
                Log.Error($"AttachmentsPanel - Link rejected. File={Path.GetFileName(path)}", exception);
                _statusBar.ShowStickyMessage($"{Path.GetFileName(path)} was not linked. {Describe(exception)}");
            }
        }

        return names;
    }
}
