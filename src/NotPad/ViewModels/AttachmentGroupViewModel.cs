using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace NotPad.ViewModels;

/// <summary>One labelled run of tiles: an hour of today, a day, a kind, or the whole note.</summary>
/// <remarks>
/// Rebuilt, never edited: the panel throws the groups away and regroups whenever the tiles, the
/// sort or the filter change, which keeps the grouping a pure function of those three.
/// </remarks>
internal sealed partial class AttachmentGroupViewModel(string title, bool hasHeader) : ObservableObject
{
    public string Title => title;

    public bool HasHeader => hasHeader;

    public ObservableCollection<AttachmentItemViewModel> Items { get; } = [];

    /// <summary>False while the filter box hides every tile in the group.</summary>
    [ObservableProperty]
    public partial bool IsVisible { get; set; } = true;

    public void RefreshVisibility() => IsVisible = Items.Any(item => item.IsMatch);
}
