using Avalonia;
using Avalonia.Input;
using Avalonia.Interactivity;
using NotPad.ViewModels.Media;

namespace NotPad.Views;

/// <summary>
/// Dragging a tile from the media panel onto the timeline, as in CapCut and Premiere: the press becomes a drag once the
/// pointer moves, the timeline shows a ghost where it would land as it is dragged over, and letting go adds it there.
/// The ghost and the drop are the timeline's (<c>TimelineViewModel.PreviewDrop</c>, <c>DropAsync</c>); this only carries
/// the pointer across. A tile let go over the player is added as its "+" adds it, a clip at the playhead.
/// </summary>
public partial class VideoEditorWindow
{
    /// <summary>What a tile carries while dragged: its name, for anything outside the editor that looks.</summary>
    internal static readonly DataFormat<string> AssetDragFormat = DataFormat.CreateStringApplicationFormat("NotPad.EditorAsset");

    private readonly PendingDrag _tileDrag = new();

    /// <summary>The tile being dragged, while it is.</summary>
    private MediaAssetViewModel? _draggedAsset;

    /// <summary>Lets the media panel's tiles be dragged and the timeline take them.</summary>
    private void WireMediaDrag()
    {
        MediaTiles.AddHandler(PointerPressedEvent, OnTilePressed, RoutingStrategies.Bubble);
        MediaTiles.AddHandler(PointerMovedEvent, OnTileMovedAsync, RoutingStrategies.Bubble);
        MediaTiles.AddHandler(PointerReleasedEvent, OnTileReleased, RoutingStrategies.Bubble);
        DragDrop.SetAllowDrop(Timeline, true);
        Timeline.AddHandler(DragDrop.DragEnterEvent, OnTimelineDragOver);
        Timeline.AddHandler(DragDrop.DragOverEvent, OnTimelineDragOver);
        Timeline.AddHandler(DragDrop.DragLeaveEvent, OnTimelineDragLeave);
        Timeline.AddHandler(DragDrop.DropEvent, OnTimelineDropAsync);
        DragDrop.SetAllowDrop(ViewerPanel, true);
        ViewerPanel.AddHandler(DragDrop.DragEnterEvent, OnPlayerDragOver);
        ViewerPanel.AddHandler(DragDrop.DragOverEvent, OnPlayerDragOver);
        ViewerPanel.AddHandler(DragDrop.DropEvent, OnPlayerDropAsync);
    }

    /// <summary>The tile under a press, unless the press was on its "+" (which handles its own).</summary>
    private static MediaAssetViewModel? TileAt(RoutedEventArgs e) => (e.Source as StyledElement)?.DataContext as MediaAssetViewModel;

    private void OnTilePressed(object? sender, PointerPressedEventArgs e)
    {
        if (TileAt(e) != null && e.GetCurrentPoint(MediaTiles).Properties.IsLeftButtonPressed)
        {
            _tileDrag.Press(e, MediaTiles);
        }
    }

    private void OnTileReleased(object? sender, PointerReleasedEventArgs e) => _tileDrag.Cancel();

    private async void OnTileMovedAsync(object? sender, PointerEventArgs e)
    {
        if (_tileDrag.TryStart(e, MediaTiles) is not { } pressed || TileAt(pressed) is not { } asset || _editor == null)
        {
            return;
        }

        _draggedAsset = asset;
        try
        {
            DataTransfer data = new();
            data.Add(DataTransferItem.Create(AssetDragFormat, asset.Name));
            await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Copy);
        }
        catch (Exception exception)
        {
            // Async void boundary: a refused or broken-off drag is not worth a dialog, but it is not silent either.
            _editor?.ReportDragFailure(exception);
        }
        finally
        {
            _draggedAsset = null;
            _editor?.Timeline.ClearDropPreview();
        }
    }

    private void OnTimelineDragOver(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_draggedAsset is not { } asset || _editor == null)
        {
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var preview = _editor.Timeline.PreviewDrop(asset, Timeline.MsAt(e.GetPosition(Timeline).X), Timeline.PixelsPerMs);
        e.DragEffects = preview.IsAccepted ? DragDropEffects.Copy : DragDropEffects.None;
    }

    /// <summary>Over the player a tile is taken as its "+" would be: at the playhead.</summary>
    private void OnPlayerDragOver(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        _editor?.Timeline.ClearDropPreview();
        e.DragEffects = _draggedAsset != null && _editor != null ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private async void OnPlayerDropAsync(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_draggedAsset is not { } asset || _editor == null)
        {
            return;
        }

        try
        {
            await _editor.Media.DropOnPlayerAsync(asset);
        }
        catch (Exception exception)
        {
            // Async void boundary: the edit paths report their own failures; anything else is logged here.
            _editor?.ReportDragFailure(exception);
        }
    }

    private void OnTimelineDragLeave(object? sender, DragEventArgs e) => _editor?.Timeline.ClearDropPreview();

    private async void OnTimelineDropAsync(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_draggedAsset is not { } asset || _editor == null)
        {
            return;
        }

        try
        {
            var preview = _editor.Timeline.PreviewDrop(asset, Timeline.MsAt(e.GetPosition(Timeline).X), Timeline.PixelsPerMs);
            await _editor.Timeline.DropAsync(preview);
        }
        catch (Exception exception)
        {
            // Async void boundary: the edit paths report their own failures; anything else is logged here.
            _editor?.ReportDragFailure(exception);
        }
    }
}
