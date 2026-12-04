using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Models;

namespace NotPad.ViewModels;

internal sealed partial class AttachmentsPanelViewModel
{
    private const string SORT_NEWEST = "Newest first";
    private const string SORT_OLDEST = "Oldest first";
    private const string SORT_NAME = "Name";
    private const string SORT_KIND = "Kind";
    private const string SORT_SIZE = "Size";
    private const int DAYS_SHOWN_BY_NAME = 6;

    private bool _regroupScheduled;

    /// <summary>Tiles arranged for display: sorted, then cut into labelled groups.</summary>
    public ObservableCollection<AttachmentGroupViewModel> Groups { get; } = [];

    public IReadOnlyList<string> SortModes { get; } =
    [
        SORT_NEWEST, SORT_OLDEST, SORT_NAME, SORT_KIND, SORT_SIZE
    ];

    [ObservableProperty]
    public partial string SortMode { get; set; } = SORT_NEWEST;

    partial void OnSortModeChanged(string value) => ScheduleRegroup();

    /// <summary>Coalesces a burst of adds into one regroup, so a 2000-row load builds the UI once.</summary>
    private void ScheduleRegroup()
    {
        if (_regroupScheduled)
        {
            return;
        }

        _regroupScheduled = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _regroupScheduled = false;
                Regroup();
            },
            DispatcherPriority.Background);
    }

    private void Regroup()
    {
        var now = DateTime.Now;
        IEnumerable<AttachmentItemViewModel> ordered = SortMode switch
        {
            SORT_OLDEST => Items.OrderBy(item => item.CreatedUtc),
            SORT_NAME => Items.OrderBy(item => item.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            SORT_KIND => Items.OrderBy(item => item.Kind).ThenByDescending(item => item.CreatedUtc),
            SORT_SIZE => Items.OrderByDescending(item => item.ByteSize),
            _ => Items.OrderByDescending(item => item.CreatedUtc)
        };

        Groups.Clear();
        AttachmentGroupViewModel? current = null;
        foreach (var item in ordered)
        {
            var (title, hasHeader) = GroupOf(item, now);
            if (current == null || !string.Equals(current.Title, title, StringComparison.Ordinal))
            {
                current = new AttachmentGroupViewModel(title, hasHeader);
                Groups.Add(current);
            }

            current.Items.Add(item);
        }

        foreach (var group in Groups)
        {
            group.RefreshVisibility();
        }
    }

    private (string Title, bool HasHeader) GroupOf(AttachmentItemViewModel item, DateTime now) => SortMode switch
    {
        SORT_NEWEST or SORT_OLDEST => (TimeGroupTitle(item.CreatedUtc.ToLocalTime(), now), true),
        SORT_KIND => (item.Kind switch
        {
            AttachmentKind.Recording => "Recordings",
            AttachmentKind.File => "Files",
            _ => "Images"
        }, true),
        _ => (string.Empty, false)
    };

    /// <summary>Today is cut by the hour, the rest of the week by day, older by date.</summary>
    private static string TimeGroupTitle(DateTime created, DateTime now)
    {
        if (created.Date == now.Date)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Today {created.Hour:00}:00 - {created.Hour + 1:00}:00");
        }

        if (created.Date == now.Date.AddDays(-1))
        {
            return "Yesterday";
        }

        if (created.Date > now.Date.AddDays(-DAYS_SHOWN_BY_NAME))
        {
            return created.ToString("dddd", CultureInfo.CurrentCulture);
        }

        return created.ToString("d MMM yyyy", CultureInfo.CurrentCulture);
    }

    /// <summary>Narrows the tiles to names, or kind badges, containing this text.</summary>
    [ObservableProperty]
    public partial string FilterText { get; set; } = string.Empty;

    partial void OnFilterTextChanged(string value)
    {
        foreach (var item in Items)
        {
            item.IsMatch = MatchesFilter(item);
        }

        foreach (var group in Groups)
        {
            group.RefreshVisibility();
        }
    }

    private bool MatchesFilter(AttachmentItemViewModel item) =>
        string.IsNullOrWhiteSpace(FilterText)
        || item.DisplayName.Contains(FilterText.Trim(), StringComparison.OrdinalIgnoreCase)
        || item.KindBadge.Contains(FilterText.Trim(), StringComparison.OrdinalIgnoreCase);
}
