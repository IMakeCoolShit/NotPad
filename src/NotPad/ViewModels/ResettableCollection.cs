using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace NotPad.ViewModels;

/// <summary>An observable collection that can swap its whole content with one Reset notification.</summary>
/// <remarks>
/// <para>
/// Filling a bound list item by item raises one Add per item, and a virtualizing panel handles each one
/// synchronously; for thousands of quick notes that is a visible stall. <see cref="ReplaceAll"/> raises a
/// single Reset instead, for the cases where nothing on screen needs to survive (a load, an emptied list).
/// </para>
/// </remarks>
internal sealed class ResettableCollection<T> : ObservableCollection<T>
{
    private const string INDEXER_NAME = "Item[]";

    private static readonly PropertyChangedEventArgs _countChanged = new(nameof(Count));
    private static readonly PropertyChangedEventArgs _indexerChanged = new(INDEXER_NAME);
    private static readonly NotifyCollectionChangedEventArgs _reset = new(NotifyCollectionChangedAction.Reset);

    /// <summary>Replaces every item with <paramref name="items"/>, raising one Reset.</summary>
    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        OnPropertyChanged(_countChanged);
        OnPropertyChanged(_indexerChanged);
        OnCollectionChanged(_reset);
    }
}
