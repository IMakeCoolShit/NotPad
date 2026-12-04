using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Services;

namespace NotPad.ViewModels;

internal sealed partial class AttachmentsPanelViewModel
{
    private AttachmentItemViewModel? _selectionAnchor;

    /// <summary>How many tiles are selected. Drives the selection bar above the grid.</summary>
    [ObservableProperty]
    public partial int SelectionCount { get; set; }

    public bool HasMultiSelection => SelectionCount > 1;

    partial void OnSelectionCountChanged(int value) => OnPropertyChanged(nameof(HasMultiSelection));

    /// <summary>The tiles in the order the user sees them, group by group.</summary>
    private IEnumerable<AttachmentItemViewModel> DisplayedItems => Groups.SelectMany(group => group.Items);

    public void SelectOnly(AttachmentItemViewModel item)
    {
        foreach (var other in Items)
        {
            other.IsSelected = ReferenceEquals(other, item);
        }

        _selectionAnchor = item;
        RefreshSelectionCount();
    }

    public void ToggleSelection(AttachmentItemViewModel item)
    {
        item.IsSelected = !item.IsSelected;
        _selectionAnchor = item;
        RefreshSelectionCount();
    }

    /// <summary>Selects everything between the anchor and <paramref name="item"/> in display order.</summary>
    public void SelectRangeTo(AttachmentItemViewModel item)
    {
        var anchor = _selectionAnchor ?? item;
        var ordered = DisplayedItems.ToList();
        var from = ordered.IndexOf(anchor);
        var to = ordered.IndexOf(item);
        if (from < 0 || to < 0)
        {
            SelectOnly(item);
            return;
        }

        var low = Math.Min(from, to);
        var high = Math.Max(from, to);
        for (var index = 0; index < ordered.Count; index++)
        {
            ordered[index].IsSelected = index >= low && index <= high;
        }

        RefreshSelectionCount();
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var item in Items)
        {
            item.IsSelected = item.IsMatch;
        }

        RefreshSelectionCount();
    }

    [RelayCommand]
    private void ClearSelection()
    {
        foreach (var item in Items)
        {
            item.IsSelected = false;
        }

        _selectionAnchor = null;
        RefreshSelectionCount();
    }

    private void RefreshSelectionCount() => SelectionCount = Items.Count(item => item.IsSelected);

    /// <summary>
    /// The tiles a verb on <paramref name="attachmentId"/> should act on: the whole selection when
    /// that tile is part of one, otherwise just the tile.
    /// </summary>
    private List<AttachmentItemViewModel> ResolveTargets(Guid attachmentId)
    {
        var item = FindItem(attachmentId);
        if (item == null)
        {
            return [];
        }

        if (item.IsSelected && SelectionCount > 1)
        {
            return Items.Where(candidate => candidate.IsSelected).ToList();
        }

        return [item];
    }

    [RelayCommand]
    private Task DeleteSelectedAsync() => DeleteManyAsync(Items.Where(item => item.IsSelected).ToList());

    [RelayCommand]
    private Task CopySelectedAsync() => ExecuteGuardedAsync(
        () => CopyToClipboardAsync(_models.Where(model => Items.Any(item => item.IsSelected && item.Id == model.Id)).ToList()),
        nameof(CopySelectedAsync));

    /// <summary>One confirmation, then every row and file, then one board refresh.</summary>
    private Task DeleteManyAsync(IReadOnlyList<AttachmentItemViewModel> targets) => ExecuteGuardedAsync(
        async () =>
        {
            if (targets.Count == 0)
            {
                return;
            }

            var message = targets.Count == 1
                ? $"Delete \"{targets[0].DisplayName}\"? This cannot be undone."
                : string.Create(CultureInfo.InvariantCulture, $"Delete {targets.Count} attachments? This cannot be undone.");

            var confirmed = await Dialogs.ConfirmAsync(
                targets.Count == 1 ? "Delete attachment" : "Delete attachments",
                message,
                DialogButtons.DELETE,
                DialogButtons.CANCEL,
                destructive: true);

            if (!confirmed)
            {
                return;
            }

            var noteId = NoteId;
            var host = Host;

            foreach (var item in targets)
            {
                await _attachments.DeleteAsync(item.Id, CancellationToken.None);
                _thumbnails.Invalidate(item.Id);

                Items.Remove(item);
                _models.RemoveAll(model => model.Id == item.Id);

                if (host != null)
                {
                    // The viewer holds its own copy of the list and would otherwise keep showing it.
                    await host.NotifyAttachmentRemovedAsync(item.Id);
                }
            }

            OnPropertyChanged(nameof(HasItems));
            RefreshSelectionCount();

            if (noteId.HasValue)
            {
                await NotifyBoardAsync(noteId.Value);
            }
        },
        nameof(DeleteManyAsync));
}
