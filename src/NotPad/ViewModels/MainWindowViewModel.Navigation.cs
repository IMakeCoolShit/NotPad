using CommunityToolkit.Mvvm.Input;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>Back/Forward between notes, this session only.</summary>
    private readonly NoteNavigationHistory _history = new();

    /// <summary>Set while Back or Forward runs, so the opens it makes are not recorded as new jumps.</summary>
    private bool _navigatingHistory;

    /// <summary>The Ctrl+P overlay.</summary>
    public QuickSwitcherViewModel Switcher { get; }

    /// <summary>Whether Back has somewhere to go. Bound to the Back button's enabled state.</summary>
    public bool CanGoBack => _history.CanGoBack;

    /// <summary>Whether Forward has somewhere to go; only after Back, and cleared by a new jump.</summary>
    public bool CanGoForward => _history.CanGoForward;

    /// <summary>Selects the note's tab, reopening it from the store when it is closed. A jump to another note is Back history.</summary>
    public Task OpenNoteAsync(Guid noteId) => ExecuteGuardedAsync(
        async () =>
        {
            var origin = CaptureHistoryEntry();
            if (await OpenNoteCoreAsync(noteId, CancellationToken.None))
            {
                RecordJump(origin, noteId, allowSameNote: false);
            }
        },
        nameof(OpenNoteAsync));

    public async Task<bool> OpenNoteAtAsync(Guid noteId, int? lineOneBased, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // The open reports its own failures; whether the tab is now the selected one is the answer.
        var origin = CaptureHistoryEntry();
        await ExecuteGuardedAsync(
            async () =>
            {
                if (await OpenNoteCoreAsync(noteId, cancellationToken))
                {
                    RecordJump(origin, noteId, allowSameNote: false);
                }
            },
            nameof(OpenNoteAtAsync));

        if (SelectedTab?.Id != noteId)
        {
            return false;
        }

        if (lineOneBased is { } line)
        {
            View?.GoToPosition(line, 1);
        }

        return true;
    }

    [RelayCommand]
    private Task ShowQuickSwitcherAsync() => Switcher.ShowAsync();

    /// <summary>Selects the note's tab, reopening it from the store when it is closed. Unguarded, and records no history.</summary>
    /// <returns>True when the note ended up as the selected tab.</returns>
    private async Task<bool> OpenNoteCoreAsync(Guid noteId, CancellationToken cancellationToken)
    {
        foreach (var tab in OpenTabs)
        {
            if (tab.Id == noteId)
            {
                ActivateTab(tab);
                return SelectedTab?.Id == noteId;
            }
        }

        await _notes.ReopenTabAsync(noteId, cancellationToken);

        var note = await _noteRows.GetAsync(noteId, cancellationToken);
        if (note == null)
        {
            // The row went away between the list being built and the row being clicked, which
            // means another action deleted it. Refreshing shows the user the truth.
            Log.Warn($"MainWindow - Note to open no longer exists. NoteId={noteId}");
            await RefreshNotesAsync(cancellationToken);
            return false;
        }

        ActivateTab(AddTab(note));
        await PersistTabOrderAsync(cancellationToken);
        return SelectedTab?.Id == noteId;
    }

    /// <summary>Alt+Left, the mouse back button or the tab bar's arrow: the note (and place) before the last jump.</summary>
    [RelayCommand]
    private Task GoBackAsync() => StepHistoryAsync(back: true);

    /// <summary>Alt+Right, the mouse forward button or the tab bar's arrow: undoes the last Back.</summary>
    [RelayCommand]
    private Task GoForwardAsync() => StepHistoryAsync(back: false);

    /// <summary>
    /// Opens the newest entry of the Back (or Forward) stack and puts its place back. A deleted note, or one that cannot be
    /// opened, is dropped and the next entry tried; a tab still closing leaves history as it is, for another try.
    /// </summary>
    private Task StepHistoryAsync(bool back) => ExecuteGuardedAsync(
        async () =>
        {
            if (_navigatingHistory)
            {
                return;
            }

            _navigatingHistory = true;
            try
            {
                while (_history.Peek(back) is { } entry)
                {
                    var open = FindOpenTab(entry.NoteId);
                    if (open?.IsClosing == true)
                    {
                        return;
                    }

                    if (open == null && !await _noteRows.ExistsAsync(entry.NoteId, CancellationToken.None))
                    {
                        _history.Drop(back, entry);
                        continue;
                    }

                    var current = CaptureHistoryEntry();
                    if (!await OpenNoteCoreAsync(entry.NoteId, CancellationToken.None))
                    {
                        _history.Drop(back, entry);
                        continue;
                    }

                    _history.Step(back, entry, current);
                    if (entry.Place is { } place)
                    {
                        View?.RestoreEditorPlace(place);
                    }

                    break;
                }
            }
            finally
            {
                _navigatingHistory = false;
                NotifyHistoryChanged();
            }
        },
        nameof(StepHistoryAsync));

    /// <summary>Where the user is now: the selected tab's note and the editor's place in it; null with no tab.</summary>
    private NoteHistoryEntry? CaptureHistoryEntry()
    {
        var tab = SelectedTab;
        return tab == null ? null : new NoteHistoryEntry(tab.Id, View?.ReadEditorPlace());
    }

    /// <summary>Records a finished jump from <paramref name="origin"/> to <paramref name="toId"/>.</summary>
    /// <remarks>
    /// Back/Forward's own step never comes here (it opens through <see cref="OpenNoteCoreAsync"/>), so a link or switcher
    /// jump the user makes while a step is still awaiting is recorded like any other.
    /// </remarks>
    private void RecordJump(NoteHistoryEntry? origin, Guid toId, bool allowSameNote)
    {
        if (origin == null || (!allowSameNote && origin.NoteId == toId))
        {
            return;
        }

        _history.Record(origin);
        NotifyHistoryChanged();
    }

    private void NotifyHistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }
}
