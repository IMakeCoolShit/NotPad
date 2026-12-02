using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Services;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>What a row in the note picker stands for.</summary>
/// <remarks>Companion types <see cref="NotePickerItemViewModel"/> and <see cref="NotePickerViewModel"/> live in this file.</remarks>
internal enum NotePickerItemKind
{
    /// <summary>The "Inbox" note, created on demand.</summary>
    Inbox = 1,

    /// <summary>The quick notes beside whichever tab is current.</summary>
    CurrentNote = 2,

    /// <summary>One particular note.</summary>
    Note = 3
}

/// <summary>One row in the note picker: a fixed choice or a search result.</summary>
internal sealed class NotePickerItemViewModel(NotePickerItemKind kind, Guid? noteId, string title, string? detail)
{
    public NotePickerItemKind Kind { get; } = kind;

    /// <summary>The note, for <see cref="NotePickerItemKind.Note"/>; null for the fixed choices.</summary>
    public Guid? NoteId { get; } = noteId;

    public string Title { get; } = title;

    public string? Detail { get; } = detail;
}

/// <summary>Type-to-search for where the quick-note box sends a jot: the fixed choices first, any note by searching.</summary>
/// <remarks>
/// <para>
/// The search, debounce and cancellation mirror <see cref="QuickSwitcherViewModel"/>: a query waits for a short pause
/// in typing, a newer query cancels the older one, and Enter runs the query as typed at that moment rather than
/// picking the previous query's top hit.
/// </para>
/// <para>
/// An empty query shows the fixed items the caller passed (Inbox, the current note, recent targets) without searching,
/// so opening the picker is instant and never touches the database.
/// </para>
/// </remarks>
internal sealed partial class NotePickerViewModel(INoteService notes, IDialogService dialogs, ILogSink log)
    : ViewModelBase(dialogs, log)
{
    internal const int MAX_RESULTS = 8;

    private const int QUERY_DEBOUNCE_MS = 150;

    private IReadOnlyList<NotePickerItemViewModel> _fixedItems = [];
    private CancellationTokenSource? _queryCancellation;
    private Task _pendingRefresh = Task.CompletedTask;
    private bool _isPicking;

    public ObservableCollection<NotePickerItemViewModel> Items { get; } = [];

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NotePickerItemViewModel? SelectedItem { get; set; }

    public bool HasItems => Items.Count > 0;

    /// <summary>Raised once with the chosen row, after which the picker is closed.</summary>
    public event EventHandler<NotePickerItemViewModel>? Picked;

    /// <summary>Raised when the picker is dismissed without a choice.</summary>
    public event EventHandler? Cancelled;

    /// <summary>Opens the picker with <paramref name="fixedItems"/> shown for an empty query.</summary>
    public Task OpenAsync(IReadOnlyList<NotePickerItemViewModel> fixedItems)
    {
        _fixedItems = fixedItems;
        _isPicking = false;
        IsOpen = true;

        // Set after IsOpen, but with an empty query the refresh below is the one that fills the list.
        Query = string.Empty;
        return StartRefresh(debounce: false);
    }

    /// <summary>Moves the highlight; wraps at both ends.</summary>
    public void MoveSelection(int step)
    {
        if (Items.Count == 0)
        {
            return;
        }

        var current = SelectedItem == null ? (step > 0 ? -1 : 0) : Items.IndexOf(SelectedItem);
        SelectedItem = Items[QuickSwitcherViewModel.Wrap(current + step, Items.Count)];
    }

    [RelayCommand]
    private Task PickSelectedAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (_isPicking)
            {
                return;
            }

            _isPicking = true;
            try
            {
                // Enter inside the debounce picks from the query as typed at Enter.
                if (!_pendingRefresh.IsCompleted)
                {
                    await StartRefresh(debounce: false);
                }

                var chosen = SelectedItem;
                if (!IsOpen || chosen == null)
                {
                    return;
                }

                Close();
                Picked?.Invoke(this, chosen);
            }
            finally
            {
                _isPicking = false;
            }
        },
        nameof(PickSelectedAsync));

    [RelayCommand]
    private void Cancel()
    {
        var wasOpen = IsOpen;
        Close();
        if (wasOpen)
        {
            Cancelled?.Invoke(this, EventArgs.Empty);
        }
    }

    partial void OnQueryChanged(string value)
    {
        if (IsOpen && !_isPicking)
        {
            _ = StartRefresh(debounce: true);
        }
    }

    private void Close()
    {
        IsOpen = false;
        CancelPendingQuery();
        Items.Clear();
        SelectedItem = null;
        OnPropertyChanged(nameof(HasItems));
    }

    private Task StartRefresh(bool debounce)
    {
        CancelPendingQuery();
        _queryCancellation = new CancellationTokenSource();
        _pendingRefresh = RefreshAsync(Query, debounce, _queryCancellation.Token);
        return _pendingRefresh;
    }

    private void CancelPendingQuery()
    {
        _queryCancellation?.Cancel();
        _queryCancellation?.Dispose();
        _queryCancellation = null;
    }

    private async Task RefreshAsync(string query, bool debounce, CancellationToken cancellationToken)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(query))
            {
                ShowItems(_fixedItems);
                return;
            }

            if (debounce)
            {
                await Task.Delay(QUERY_DEBOUNCE_MS, cancellationToken);
            }

            var summaries = await notes.SearchPageAsync(query, 0, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            ShowItems([.. summaries.Take(MAX_RESULTS).Select(summary =>
                new NotePickerItemViewModel(NotePickerItemKind.Note, summary.Id, summary.Title, detail: null))]);
        }
        catch (OperationCanceledException)
        {
            // A newer query or closing the picker superseded this one.
        }
        catch (Exception exception)
        {
            Log.Error($"{nameof(NotePickerViewModel)} - Search failed.", exception);
        }
    }

    private void ShowItems(IReadOnlyList<NotePickerItemViewModel> items)
    {
        Items.Clear();
        foreach (var item in items)
        {
            Items.Add(item);
        }

        SelectedItem = Items.Count > 0 ? Items[0] : null;
        OnPropertyChanged(nameof(HasItems));
    }
}
