using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Services;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>Ctrl+P: type part of a note's title or text, press Enter, and that note is the active tab.</summary>
/// <remarks>
/// <para>
/// Results come from the same search the side panel uses, so title matches rank above body matches
/// and an empty query lists the most recently changed notes.
/// </para>
/// <para>
/// Body search reads every note, so a query waits for a short pause in typing, and a newer query
/// cancels the older one. Enter runs the query as typed at that moment, skipping the pause: typing
/// "todo" and pressing Enter at once opens the "todo" match, not whatever the previous letters had
/// found. It then opens the note before closing, so keys typed straight after never reach the
/// previously active note.
/// </para>
/// </remarks>
internal sealed partial class QuickSwitcherViewModel(
    INoteService notes,
    LanguageCatalog languages,
    INoteListCommands commands,
    IDialogService dialogs,
    ILogSink log) : ViewModelBase(dialogs, log)
{
    private const int MAX_RESULTS = 50;

    private const int QUERY_DEBOUNCE_MS = 150;

    private CancellationTokenSource? _queryCancellation;
    private Task _pendingRefresh = Task.CompletedTask;
    private bool _isOpening;

    public ObservableCollection<NoteListItemViewModel> Results { get; } = [];

    [ObservableProperty]
    public partial bool IsOpen { get; set; }

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    public partial NoteListItemViewModel? SelectedResult { get; set; }

    public bool HasResults => Results.Count > 0;

    /// <summary>"No matching notes" only once a query has actually come back empty.</summary>
    public bool ShowNoMatches => !HasResults && !_isSearching;

    private bool _isSearching;

    public Task ShowAsync()
    {
        Query = string.Empty;
        IsOpen = true;
        return StartRefresh(debounce: false);
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
        CancelPendingQuery();
        Results.Clear();
        SelectedResult = null;
        OnPropertyChanged(nameof(HasResults));
        SetSearching(false);
    }

    /// <summary>Moves the highlight; wraps at both ends.</summary>
    public void MoveSelection(int step)
    {
        if (Results.Count == 0)
        {
            return;
        }

        var current = SelectedResult == null ? (step > 0 ? -1 : 0) : Results.IndexOf(SelectedResult);
        SelectedResult = Results[Wrap(current + step, Results.Count)];
    }

    /// <summary>Index arithmetic shared with tab cycling: <paramref name="index"/> folded into 0..count-1.</summary>
    public static int Wrap(int index, int count) => ((index % count) + count) % count;

    [RelayCommand]
    private Task OpenSelectedAsync() => ExecuteGuardedAsync(
        async () =>
        {
            if (_isOpening)
            {
                return;
            }

            // Freezes the query: keystrokes after Enter no longer restart the search.
            _isOpening = true;
            var queryAtEnter = Query;
            try
            {
                // Enter inside the debounce runs the query as typed at Enter, rather than opening the previous query's
                // top hit once a later keystroke cancels the pending one.
                if (!_pendingRefresh.IsCompleted)
                {
                    await StartRefresh(debounce: false);
                }

                var chosen = SelectedResult;
                if (!IsOpen || chosen == null)
                {
                    return;
                }

                // Open first, close second: until the note is the active tab, focus stays in the switcher instead of
                // going back to the previous note, where type-ahead would land.
                await commands.OpenNoteAsync(chosen.Id);
                Close();
            }
            finally
            {
                _isOpening = false;

                // Text typed while opening was not searched; when the switcher is still open, show its results.
                if (IsOpen && !string.Equals(Query, queryAtEnter, StringComparison.Ordinal))
                {
                    _ = StartRefresh(debounce: false);
                }
            }
        },
        nameof(OpenSelectedAsync));

    partial void OnQueryChanged(string value)
    {
        if (IsOpen && !_isOpening)
        {
            _ = StartRefresh(debounce: true);
        }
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
        SetSearching(true);
        try
        {
            if (debounce)
            {
                await Task.Delay(QUERY_DEBOUNCE_MS, cancellationToken);
            }

            var summaries = await notes.SearchPageAsync(query, 0, cancellationToken);
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            Results.Clear();
            foreach (var summary in summaries.Take(MAX_RESULTS))
            {
                Results.Add(new NoteListItemViewModel(summary, languages.GetDisplayName(summary.LanguageId), commands));
            }

            SelectedResult = Results.Count > 0 ? Results[0] : null;
            OnPropertyChanged(nameof(HasResults));
            SetSearching(false);
        }
        catch (OperationCanceledException)
        {
            // A newer query or closing the switcher superseded this one.
        }
        catch (Exception exception)
        {
            Log.Error($"{nameof(QuickSwitcherViewModel)} - Search failed.", exception);
            SetSearching(false);
        }
    }

    private void SetSearching(bool value)
    {
        _isSearching = value;
        OnPropertyChanged(nameof(ShowNoMatches));
    }
}
