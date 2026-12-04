using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NotPad.ViewModels;
using NotPad.Views.Controls;

namespace NotPad.Views;

public partial class NoteEditorView
{
    private void OpenWebLink(Uri uri) => OpenWebAddress?.Invoke(uri);

    // --- attachment links (normal notes only) -----------------------------

    private bool IsAttachmentName(string inner) => FindAttachment(AttachmentLink.ParseLink(inner).Name) != null;

    private void OpenAttachmentLink(string name, long? positionMs)
    {
        var item = FindAttachment(name);
        if (item != null && _attachments != null)
        {
            _ = _attachments.OpenLinkedAttachmentAsync(item.Id, positionMs);
        }
    }

    private AttachmentItemViewModel? FindAttachment(string name) =>
        _attachments?.Items.FirstOrDefault(item => string.Equals(item.DisplayName, name, StringComparison.Ordinal));

    private void OnAttachmentItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        Editor.InvalidateVisual();

    private void OnAttachmentRenamed(object? sender, AttachmentRenamedEventArgs e)
    {
        if (_tab == null || _tab.IsHugeFile || _tab.Id != e.NoteId)
        {
            return;
        }

        Editor.RenameAttachmentLinks(e.OldName, e.NewName);
    }

    // --- drag and drop ----------------------------------------------------

    private static void OnZoneDragOver(object? sender, DragEventArgs e)
    {
        if (GetDroppedLocalPaths(e).Count == 0)
        {
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnZoneDropAsync(object? sender, DragEventArgs e)
    {
        var paths = GetDroppedLocalPaths(e);
        var open = OpenFileIntoNote;
        if (paths.Count == 0 || open == null)
        {
            return;
        }

        e.Handled = true;
        await open(paths[0]);
    }

    private async void OnBrowseClickAsync(object? sender, RoutedEventArgs e)
    {
        var browse = BrowseForFile;
        if (browse != null)
        {
            await browse();
        }
    }

    private void OnEditorDragOver(object? sender, DragEventArgs e)
    {
        if (!CanEdit || _tab is { IsHugeFile: true })
        {
            return;   // no attachment/quick-note drops onto a huge file
        }

        if (QuickNotesPanelView.ReadDraggedIds(e).Count > 0)
        {
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
            return;
        }

        if (GetDroppedImageNames(e).Count == 0)
        {
            return;
        }

        e.DragEffects = DragDropEffects.Link;
        e.Handled = true;
    }

    private async void OnEditorDropAsync(object? sender, DragEventArgs e)
    {
        if (!CanEdit || _tab is { IsHugeFile: true })
        {
            return;
        }

        var names = GetDroppedImageNames(e);
        var quickNoteIds = QuickNotesPanelView.ReadDraggedIds(e);
        if (names.Count == 0 && quickNoteIds.Count == 0)
        {
            return;
        }

        e.Handled = true;

        var (line, column) = Editor.PositionFromPoint(e.GetPosition(Editor));

        if (quickNoteIds.Count > 0)
        {
            await InsertQuickNotesAtAsync(line, column, quickNoteIds);
            return;
        }

        var paths = GetDroppedLocalPaths(e);
        if (paths.Count > 0 && _attachments != null)
        {
            names = [.. await _attachments.LinkDroppedPathsAsync(paths)];
            if (names.Count == 0)
            {
                return;
            }
        }

        var text = AttachmentLinkText.FormatLinks(names);
        Editor.MoveCaretTo(line, column);
        Editor.Insert(text);
        FocusEditor();
    }

    private static List<string> GetDroppedLocalPaths(DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files == null)
        {
            return [];
        }

        List<string> paths = [];
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private static List<string> GetDroppedImageNames(DragEventArgs e)
    {
        if (!string.IsNullOrEmpty(e.DataTransfer.TryGetValue(AttachmentLinkText.DragFormat)))
        {
            return AttachmentLinkText.ReadDraggedNames(e);
        }

        var files = e.DataTransfer.TryGetFiles();
        if (files == null)
        {
            return [];
        }

        return files
            .Select(file => file.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();
    }
}
