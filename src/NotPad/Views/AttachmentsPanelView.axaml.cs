using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The thumbnail grid, the capture buttons and the REC indicator.</summary>
/// <remarks>
/// The code-behind is for the tile gestures (double-click, Enter, F2, Delete, drag), which a binding cannot
/// express: a <c>Button</c> would fire on a single click and steal the context menu.
/// </remarks>
public partial class AttachmentsPanelView : UserControl
{
    private const string THUMB_TILE_CLASS = "thumbTile";

    private readonly PendingDrag _tileDrag = new();
    private AttachmentsPanelViewModel? _panel;

    public AttachmentsPanelView()
    {
        InitializeComponent();

        // Files dropped anywhere on the panel are imported. Bubble, handled events too, for the
        // same reason as the editor: Avalonia raises drag events on the bubble route only.
        DropRoot.AddHandler(DragDrop.DragEnterEvent, OnPanelDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        DropRoot.AddHandler(DragDrop.DragOverEvent, OnPanelDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        DropRoot.AddHandler(DragDrop.DropEvent, OnPanelDropAsync, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_panel != null)
        {
            _panel.FreshTileAdded -= OnFreshTileAdded;
        }

        _panel = DataContext as AttachmentsPanelViewModel;
        if (_panel != null)
        {
            _panel.FreshTileAdded += OnFreshTileAdded;
        }
    }

    /// <summary>Scrolls a just-added tile into sight once it has been laid out, so a save or import is seen to land.</summary>
    private void OnFreshTileAdded(object? sender, AttachmentItemViewModel item) =>
        Dispatcher.UIThread.Post(
            () => this.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(tile => ReferenceEquals(tile.DataContext, item) && tile.Classes.Contains(THUMB_TILE_CLASS))
                ?.BringIntoView(),
            DispatcherPriority.Loaded);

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

    private static void Invoke(object? sender, Func<AttachmentItemViewModel, ICommand> selector) =>
        ItemCommand.Invoke(sender, selector);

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

            _tileDrag.Press(e, tile);
        }
        else if (properties.IsRightButtonPressed && !item.IsSelected)
        {
            panel.SelectOnly(item);
        }
    }

    /// <summary>Drags the tile's display name, so the editor can write it as a bracketed link.</summary>
    private async void OnTilePointerMovedAsync(object? sender, PointerEventArgs e)
    {
        if (sender is not Control { DataContext: AttachmentItemViewModel item } tile || _tileDrag.TryStart(e, tile) is not { } pressed)
        {
            return;
        }

        // Dragging a selected tile drags the whole selection.
        var items = DataContext is AttachmentsPanelViewModel panel
            ? panel.ResolveDragItems(item.Id)
            : [item];

        try
        {
            await DragDrop.DoDragDropAsync(pressed, AttachmentLinkText.CreateDragData(items), DragDropEffects.Link);
        }
        catch (Exception exception)
        {
            // Async void boundary: a refused or interrupted drag is not worth a dialog, but it is
            // not silent either.
            item.ReportDragFailure(exception);
        }
    }

    private void OnTilePointerReleased(object? sender, PointerReleasedEventArgs e) => _tileDrag.Cancel();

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

    /// <summary>The tick in the tile's corner: toggles membership and nothing else.</summary>
    /// <remarks>
    /// Handled before the tile's own press handler, so a click on the tick never counts as a plain click that would
    /// collapse the selection back to one tile.
    /// </remarks>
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

            case Key.E when e.KeyModifiers == KeyModifiers.None:
                e.Handled = true;
                Invoke(sender, item => item.EditVideoCommand);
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
