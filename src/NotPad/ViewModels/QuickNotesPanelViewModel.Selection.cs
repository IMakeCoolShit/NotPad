using CommunityToolkit.Mvvm.Input;

namespace NotPad.ViewModels;

internal sealed partial class QuickNotesPanelViewModel
{
    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in ShownItems)
        {
            if (!item.IsSelected)
            {
                item.IsSelected = true;
                _selectionOrder.Add(item);
            }
        }

        SelectionCount = _selectionOrder.Count;
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var item in Items)
        {
            item.IsSelected = false;
        }

        _selectionOrder.Clear();
        SelectionCount = 0;
    }

    [RelayCommand]
    private void ClearFilter() => Filter = string.Empty;

    public void SelectOnly(QuickNoteItemViewModel item)
    {
        foreach (var other in Items)
        {
            other.IsSelected = ReferenceEquals(other, item);
        }

        _selectionOrder.Clear();
        _selectionOrder.Add(item);
        SelectionCount = 1;
    }

    public void ToggleSelection(QuickNoteItemViewModel item)
    {
        item.IsSelected = !item.IsSelected;
        if (item.IsSelected)
        {
            _selectionOrder.Add(item);
        }
        else
        {
            _selectionOrder.Remove(item);
        }

        SelectionCount = _selectionOrder.Count;
    }

    public void SelectRangeTo(QuickNoteItemViewModel item)
    {
        var anchor = _selectionOrder.Count > 0 ? _selectionOrder[^1] : item;
        var from = ShownItems.IndexOf(anchor);
        var to = ShownItems.IndexOf(item);
        if (from < 0 || to < 0)
        {
            SelectOnly(item);
            return;
        }

        var step = to >= from ? 1 : -1;
        for (var index = from; index != to + step; index += step)
        {
            var candidate = ShownItems[index];
            if (!candidate.IsSelected)
            {
                candidate.IsSelected = true;
                _selectionOrder.Add(candidate);
            }
        }

        SelectionCount = _selectionOrder.Count;
    }

    public void ReportDragFailure(Exception exception) =>
        Log.Warn($"QuickNotes - A drag could not start. Reason={exception.Message}");
}
