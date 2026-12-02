using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The thumbnail grid, the capture buttons and the REC indicator.</summary>
/// <remarks>
/// <para>
/// The code-behind exists only for the tile gestures. Double-click to open, Enter to open, F2 to
/// rename and Delete to delete are all things a person tries without being told, and none of them
/// can be expressed as a binding — a <c>Button</c> would fire on a single click and steal the
/// context menu.
/// </para>
/// </remarks>
public partial class AttachmentsPanelView : UserControl
{
    /// <summary>How far the pointer travels with the button held before a press becomes a drag.</summary>
    private const double DRAG_START_DISTANCE = 6;

    private PointerPressedEventArgs? _pendingDrag;
    private Point _pressPoint;

    public AttachmentsPanelView()
    {
        InitializeComponent();

        // Files dropped anywhere on the panel are imported. Bubble, handled events too, for the
        // same reason as the editor: Avalonia raises drag events on the bubble route only.
        DropRoot.AddHandler(DragDrop.DragEnterEvent, OnPanelDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        DropRoot.AddHandler(DragDrop.DragOverEvent, OnPanelDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        DropRoot.AddHandler(DragDrop.DropEvent, OnPanelDropAsync, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static List<string> GetDroppedPaths(DragEventArgs e)
    {
        // A tile being dragged out of this panel carries no files, so it falls through here and
        // is never re-imported onto itself.
        var files = e.DataTransfer.TryGetFiles();
        if (files == null)
        {
            return [];
        }

        List<string> paths = [];
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private void OnPanelDragOver(object? sender, DragEventArgs e)
    {
        if (GetDroppedPaths(e).Count == 0)
        {
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnPanelDropAsync(object? sender, DragEventArgs e)
    {
        var paths = GetDroppedPaths(e);
        if (paths.Count == 0 || DataContext is not AttachmentsPanelViewModel panel)
        {
            return;
        }

        e.Handled = true;
        await panel.ImportDroppedPathsAsync(paths);
    }

    private static void Invoke(object? sender, Func<AttachmentItemViewModel, ICommand> selector)
    {
        if (sender is Control { DataContext: AttachmentItemViewModel item })
        {
            var command = selector(item);
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }
        }
    }

    /// <summary>
    /// Takes focus on a click, so the keyboard gestures below reach the tile that was clicked.
    /// </summary>
    /// <remarks>
    /// Avalonia does not focus a plain <c>Border</c> on pointer press even when it is focusable —
    /// only controls that ask for it, such as buttons and text boxes, do that for themselves.
    /// Without this the documented Enter, F2 and Delete gestures land on nothing at all.
    /// </remarks>
    private void OnTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: AttachmentItemViewModel item } tile || DataContext is not AttachmentsPanelViewModel panel)
        {
            return;
        }

        tile.Focus();

        var properties = e.GetCurrentPoint(tile).Properties;
        var modifiers = e.KeyModifiers;

        if (properties.IsLeftButtonPressed)
        {
            if (modifiers.HasFlag(KeyModifiers.Control))
            {
                panel.ToggleSelection(item);
            }
            else if (modifiers.HasFlag(KeyModifiers.Shift))
            {
                panel.SelectRangeTo(item);
            }
            else if (!item.IsSelected)
            {
                // A plain click on a selected tile keeps the selection, so a group can be dragged.
                panel.SelectOnly(item);
            }

            // Remembered, not acted on: the drag only starts once the pointer has moved, so a
            // click, a double-click and the context menu all keep working.
            _pendingDrag = e;
            _pressPoint = e.GetPosition(tile);
        }
        else if (properties.IsRightButtonPressed && !item.IsSelected)
        {
            panel.SelectOnly(item);
        }
    }

    /// <summary>Drags the tile's display name, so the editor can write it as a bracketed link.</summary>
    private async void OnTilePointerMovedAsync(object? sender, PointerEventArgs e)
    {
        if (_pendingDrag == null || sender is not Control { DataContext: AttachmentItemViewModel item } tile)
        {
            return;
        }

        if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed)
        {
            _pendingDrag = null;
            return;
        }

        var delta = e.GetPosition(tile) - _pressPoint;
        if (Math.Abs(delta.X) < DRAG_START_DISTANCE && Math.Abs(delta.Y) < DRAG_START_DISTANCE)
        {
            return;
        }

        var pressed = _pendingDrag;
        _pendingDrag = null;

        // Dragging a selected tile drags the whole selection; names travel newline-separated.
        var names = DataContext is AttachmentsPanelViewModel panel
            ? panel.ResolveDragNames(item.Id)
            : [item.DisplayName];
        var payload = string.Join(NoteEditorView.DRAG_NAME_SEPARATOR, names);

        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NoteEditorView.AttachmentNameFormat, payload));
        data.Add(DataTransferItem.CreateText(payload));

        try
        {
            await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Link);
        }
        catch (Exception exception)
        {
            // Async void boundary: a refused or interrupted drag is not worth a dialog, but it is
            // not silent either.
            item.ReportDragFailure(exception);
        }
    }

    private void OnTilePointerReleased(object? sender, PointerReleasedEventArgs e) => _pendingDrag = null;

    /// <summary>The tick in the tile's corner: toggles membership, and nothing else happens.</summary>
    /// <remarks>
    /// Handled here, before the tile's own press handler, so a click on the tick never counts as
    /// a plain click that would collapse the selection back to one tile.
    /// </remarks>
    /// <summary>The pencil in the tile's corner: straight into the viewer with a tool in hand.</summary>
    private void OnTileMarkUpPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: AttachmentItemViewModel item } pencil
            || !e.GetCurrentPoint(pencil).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        if (item.MarkUpCommand.CanExecute(null))
        {
            item.MarkUpCommand.Execute(null);
        }
    }

    private void OnTileCheckPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: AttachmentItemViewModel item } check
            || DataContext is not AttachmentsPanelViewModel panel
            || !e.GetCurrentPoint(check).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        panel.ToggleSelection(item);
    }

    private void OnTileDoubleTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
        Invoke(sender, item => item.OpenCommand);
    }

    private void OnTileKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                Invoke(sender, item => item.OpenCommand);
                break;

            case Key.F2:
                e.Handled = true;
                Invoke(sender, item => item.RenameCommand);
                break;

            case Key.M when e.KeyModifiers == KeyModifiers.None:
                e.Handled = true;
                Invoke(sender, item => item.MarkUpCommand);
                break;

            case Key.Delete:
                e.Handled = true;
                Invoke(sender, item => item.DeleteCommand);
                break;

            case Key.C when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                e.Handled = true;
                Invoke(sender, item => item.CopyCommand);
                break;

            case Key.A when e.KeyModifiers.HasFlag(KeyModifiers.Control):
                e.Handled = true;
                (DataContext as AttachmentsPanelViewModel)?.SelectAllCommand.Execute(null);
                break;

            case Key.Escape:
                e.Handled = true;
                (DataContext as AttachmentsPanelViewModel)?.ClearSelectionCommand.Execute(null);
                break;

            default:
                break;
        }
    }
}
