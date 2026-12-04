using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>The tab each scope last had active, so switching back to a folder returns to it. Session only.</summary>
    private readonly Dictionary<NoteListScope, Guid> _activeTabByScope = [];

    /// <summary>Notes this window moved with Move to Folder since the last tab-folder read: their tab leaves the strip instead of being followed.</summary>
    private readonly HashSet<Guid> _movedHere = [];

    /// <summary>The tab <see cref="ActivateTab"/> is switching the dropdown for; read by the scope handler it triggers.</summary>
    private NoteTabViewModel? _activating;

    /// <summary>Bumped per tab-folder read; an older read that finishes after a newer one is discarded.</summary>
    private int _tabFoldersGeneration;

    /// <summary>Bumped per scope change; only the newest choice is written, so rapid switching cannot store a folder passed through.</summary>
    private int _scopePersistGeneration;

    /// <summary>The scope writes, chained, so an older write can never land after a newer one.</summary>
    private Task _scopePersistTail = Task.CompletedTask;

    /// <summary>The side panel's folders: which notes the board lists and which open tabs the strip shows, and where Ctrl+N files a new one.</summary>
    public FolderListViewModel Folders { get; }

    /// <summary>The board and the tab strip follow the chosen folder; the choice is kept for the next start.</summary>
    private void OnFolderScopeChanged(object? sender, EventArgs e)
    {
        ShowTabs(_activating ?? PickTabForScope());
        _ = ExecuteGuardedAsync(() => RefreshNotesAsync(CancellationToken.None), nameof(OnFolderScopeChanged));
        _scopePersistTail = PersistScopeAsync(_scopePersistTail, ++_scopePersistGeneration);
    }

    /// <summary>A note changed folder: its tab may leave or join the strip, and the board may gain or lose it.</summary>
    private void OnFolderNotesMoved(object? sender, EventArgs e)
    {
        if (Folders.LastMovedNoteId is { } movedId)
        {
            _movedHere.Add(movedId);
        }

        _ = ExecuteGuardedAsync(
            async () =>
            {
                await RefreshTabFoldersAsync(CancellationToken.None);
                await RefreshNotesAsync(CancellationToken.None);
            },
            nameof(OnFolderNotesMoved));
    }

    /// <summary>A folder appeared or went: a tab whose folder was not listed may belong elsewhere now.</summary>
    private void OnFoldersReloaded(object? sender, EventArgs e) => ReconcileVisibleTabs();

    /// <summary>Remembers the scope once the previous write has ended, unless a newer choice is already queued.</summary>
    /// <remarks>Fire-and-forget: a failure costs only the choice at the next start, so it is logged. Never throws.</remarks>
    private async Task PersistScopeAsync(Task previous, int generation)
    {
        // WhenAny only waits: the previous write logs its own failure.
        await Task.WhenAny(previous);
        if (generation != _scopePersistGeneration)
        {
            return;
        }

        var scope = Folders.Scope;
        try
        {
            await _appMeta.SetJsonAsync(
                AppConstants.META_KEY_NOTE_LIST_SCOPE, new StoredNoteListScope(scope.Kind, scope.FolderId), CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.Warn($"MainWindow - note list scope not saved - Kind={scope.Kind} Reason={exception.GetType().Name}");
        }
    }

    /// <summary>The stored form of <see cref="NoteListScope"/> (the metadata JSON helpers take reference types).</summary>
    private sealed record StoredNoteListScope(NoteListScopeKind Kind, Guid? FolderId)
    {
        public NoteListScope ToScope() => Kind switch
        {
            NoteListScopeKind.Folder when FolderId is { } id => NoteListScope.InFolder(id),
            NoteListScopeKind.Unfiled => NoteListScope.Unfiled,
            _ => NoteListScope.All
        };
    }

    /// <summary>The folder the board showed last time; one deleted since falls back to All notes.</summary>
    private async Task RestoreScopeAsync()
    {
        var stored = await _appMeta.GetJsonAsync<StoredNoteListScope>(AppConstants.META_KEY_NOTE_LIST_SCOPE, CancellationToken.None);
        await Folders.LoadAsync(stored?.ToScope() ?? NoteListScope.All);
    }

    /// <summary>Whether the dropdown's current folder shows <paramref name="tab"/>.</summary>
    private bool IsShown(NoteTabViewModel tab) => Folders.Shows(Folders.Scope, tab.FolderId);

    /// <summary>Makes <paramref name="tab"/> active; when the selected folder hides it, the dropdown first switches to the tab's folder.</summary>
    /// <remarks>Every "open this note" path comes here, so a note is never opened invisibly behind another folder.</remarks>
    private NoteTabViewModel ActivateTab(NoteTabViewModel tab)
    {
        if (!IsShown(tab))
        {
            _activating = tab;
            try
            {
                // Raises ScopeChanged synchronously; its handler shows the new folder's tabs with this one active.
                Folders.SelectScope(Folders.ScopeOf(tab.FolderId));
            }
            finally
            {
                _activating = null;
            }
        }

        if (!ReferenceEquals(SelectedTab, tab))
        {
            ShowTabs(tab);
        }

        return tab;
    }

    /// <summary>
    /// Brings the strip in line with the selected folder and activates <paramref name="select"/> (null: none). Adds the newly shown tabs first,
    /// selects, and only then removes the hidden ones, so the strip never loses its selected item mid-switch.
    /// </summary>
    /// <remarks>
    /// Removing the selected item from the strip's items makes it write <c>SelectedTab = null</c> back, which would flash the
    /// welcome view and record a null activation between the two folders. <see cref="VisibleTabs"/> is always an in-order
    /// subsequence of <see cref="OpenTabs"/>, so one forward pass places every insert.
    /// </remarks>
    private void ShowTabs(NoteTabViewModel? select)
    {
        var scope = Folders.Scope;
        HashSet<NoteTabViewModel> shown = [.. OpenTabs.Where(tab => Folders.Shows(scope, tab.FolderId))];
        if (select != null)
        {
            shown.Add(select);
        }

        var visibleIndex = 0;
        foreach (var tab in OpenTabs)
        {
            if (visibleIndex < VisibleTabs.Count && ReferenceEquals(VisibleTabs[visibleIndex], tab))
            {
                visibleIndex++;
            }
            else if (shown.Contains(tab))
            {
                VisibleTabs.Insert(visibleIndex, tab);
                visibleIndex++;
            }
        }

        SelectedTab = select;

        for (var i = VisibleTabs.Count - 1; i >= 0; i--)
        {
            if (!shown.Contains(VisibleTabs[i]))
            {
                VisibleTabs.RemoveAt(i);
            }
        }
    }

    /// <summary>The tab to show when the dropdown changes: the folder's last active one, else the current one if it stays, else the first.</summary>
    private NoteTabViewModel? PickTabForScope()
    {
        if (_activeTabByScope.TryGetValue(Folders.Scope, out var lastId) && FindOpenTab(lastId) is { } last && IsShown(last))
        {
            return last;
        }

        if (SelectedTab is { } current && IsShown(current))
        {
            return current;
        }

        return OpenTabs.FirstOrDefault(IsShown);
    }

    /// <summary>
    /// After tab folders changed: keeps the active tab if its folder is still shown. When it is not, a note this window moved
    /// itself leaves and its nearest shown neighbour (right first) takes over; one moved by anyone else is followed.
    /// </summary>
    /// <remarks>
    /// Following switches the dropdown to the note's folder. A move made by another copy or the MCP server, or a folder
    /// that only now became listed, has no gesture of the user's behind it, and swapping the document under the caret
    /// would send the rest of the sentence into another note.
    /// </remarks>
    private void ReconcileVisibleTabs()
    {
        var current = SelectedTab;
        if (current == null || IsShown(current))
        {
            // A tab that arrives in a folder with no active tab does not take focus.
            ShowTabs(current);
            return;
        }

        if (!_movedHere.Contains(current.Id))
        {
            ActivateTab(current);
            return;
        }

        var index = VisibleTabs.IndexOf(current);
        var candidate = VisibleTabs.Skip(index + 1).FirstOrDefault(IsShown)
            ?? VisibleTabs.Take(Math.Max(index, 0)).LastOrDefault(IsShown)
            ?? OpenTabs.FirstOrDefault(IsShown);
        ShowTabs(candidate);
    }

    /// <summary>Re-reads the folder of every open tab's note and moves tabs in or out of the strip. A newer read wins.</summary>
    /// <remarks>
    /// Only the tabs open when the read started are updated: a note created meanwhile is written in two steps (created,
    /// then filed), and a read between them would otherwise take its new tab out of the folder the user is typing in.
    /// </remarks>
    private async Task RefreshTabFoldersAsync(CancellationToken cancellationToken)
    {
        var generation = ++_tabFoldersGeneration;
        List<NoteTabViewModel> tabs = [.. OpenTabs];
        if (tabs.Count == 0)
        {
            return;
        }

        var folders = await _noteRows.ListFoldersAsync([.. tabs.Select(tab => tab.Id)], cancellationToken);
        if (generation != _tabFoldersGeneration || _disposed)
        {
            return;
        }

        foreach (var tab in tabs)
        {
            if (_openTabsById.TryGetValue(tab.Id, out var open) && ReferenceEquals(open, tab) && folders.TryGetValue(tab.Id, out var folderId))
            {
                tab.FolderId = folderId;
            }
        }

        ReconcileVisibleTabs();

        // Every move this window made before the read started is in it now, and has been handled.
        _movedHere.Clear();
    }

    /// <summary>
    /// Files a note the shell just created (a template, a file) in the folder being looked at, so opening it
    /// does not switch the dropdown away. Best effort: a failure leaves it unfiled, and the dropdown then follows it.
    /// </summary>
    /// <returns>The folder it was filed in, or null when it stays where it was.</returns>
    private async Task<Guid?> FileInScopeAsync(Guid noteId, CancellationToken cancellationToken)
    {
        if (Folders.Scope is not { Kind: NoteListScopeKind.Folder, FolderId: { } folderId })
        {
            return null;
        }

        try
        {
            return await _noteFolders.MoveNoteAsync(noteId, folderId, cancellationToken) ? folderId : null;
        }
        catch (DataStoreException exception)
        {
            // The row is already open: throwing here would leave it without a tab until the next start.
            Log.Warn($"MainWindow - new note left unfiled - NoteId={noteId} FolderId={folderId} Failure={exception.Failure}");
            return null;
        }
    }

    /// <summary>A note the shell creates for the user's own gesture, filed in the folder being looked at.</summary>
    private Task<Note> CreateNoteInScopeAsync(CancellationToken cancellationToken) =>
        Folders.Scope is { Kind: NoteListScopeKind.Folder, FolderId: { } folderId }
            ? _notes.CreateInFolderAsync(folderId, cancellationToken)
            : _notes.CreateAsync(cancellationToken: cancellationToken);
}
