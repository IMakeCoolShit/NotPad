using System.Globalization;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Sync;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    private const string SYNC_FOLDER_MISSING_MESSAGE = "Sync folder not found. Sync is paused until it is back.";

    internal const string SYNC_FOLDER_INSIDE_DATA_MESSAGE =
        "The sync folder is inside NotPad's data folder, so sync is off. Choose another folder in Settings > Folder sync.";

    private IFolderSyncService? _sync;

    /// <summary>"Sync folder is inside the data folder" is said once per session.</summary>
    private bool _syncFolderInsideDataShown;

    /// <summary>"Sync could not handle N file(s)" is said once per session.</summary>
    private bool _syncNeedsAttentionShown;

    /// <summary>"Sync folder not found" is said once per session, not after every pass.</summary>
    private bool _syncFolderMissingShown;

    /// <summary>
    /// Whether a note has typing not yet in the database. Called by folder sync on its own thread, so it reads a
    /// concurrent map and the tab's volatile flag and never touches the UI thread.
    /// </summary>
    /// <remarks>
    /// A false answer that goes stale a moment later is safe: the import is a conditional rewrite, so the tab's next
    /// autosave comes back stale and its conflict path keeps the typed text.
    /// </remarks>
    public bool IsNoteBeingEdited(Guid noteId) =>
        _openTabsById.TryGetValue(noteId, out var tab) && tab.HasPendingEdits;

    /// <summary>Connects folder sync: it asks which notes are being edited, and its results reach the status strip.</summary>
    public void AttachSync(IFolderSyncService sync)
    {
        if (_sync != null)
        {
            _sync.PassCompleted -= OnSyncPassCompleted;
        }

        _sync = sync;
        sync.IsNoteBeingEdited = IsNoteBeingEdited;
        sync.PassCompleted += OnSyncPassCompleted;
    }

    // Raised on the sync thread.
    private void OnSyncPassCompleted(object? sender, FolderSyncReport report) =>
        Dispatcher.UIThread.Post(() => ShowSyncResult(report));

    /// <summary>
    /// Conflicts stay on screen. A missing folder, a folder inside the data folder, and files sync could not handle
    /// (errors, or files too large or not UTF-8) are each said once per session, so a pass every minute does not nag.
    /// </summary>
    internal void ShowSyncResult(FolderSyncReport report)
    {
        if (_disposed)
        {
            return;
        }

        if (report.Conflicts > 0)
        {
            StatusBar.ShowStickyMessage(string.Create(
                CultureInfo.InvariantCulture,
                $"Sync kept both versions of {report.Conflicts} note(s). Copies are in {AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME}."));
            return;
        }

        if (report.Problem == SyncProblem.FolderMissing && !_syncFolderMissingShown)
        {
            _syncFolderMissingShown = true;
            StatusBar.ShowStickyMessage(SYNC_FOLDER_MISSING_MESSAGE);
            return;
        }

        if (report.Problem == SyncProblem.FolderInsideDataRoot && !_syncFolderInsideDataShown)
        {
            _syncFolderInsideDataShown = true;
            StatusBar.ShowStickyMessage(SYNC_FOLDER_INSIDE_DATA_MESSAGE);
            return;
        }

        if (report.NeedsAttention && !_syncNeedsAttentionShown)
        {
            _syncNeedsAttentionShown = true;
            StatusBar.ShowStickyMessage(string.Create(
                CultureInfo.InvariantCulture,
                $"Sync could not handle {report.Errors + report.Unsyncable} file(s); see Settings > Folder sync."));
        }
    }

    // The database changed on disk. It may have been this process — the watcher cannot tell — so the
    // sync below applies only what is genuinely new and does nothing when the change was our own.
    private void OnDatabaseChangedExternally(object? sender, EventArgs e)
    {
        // Our own saves arrive here too; the sync loop debounces and coalesces the requests.
        _sync?.RequestPass();
        Dispatcher.UIThread.Post(() => _ = SyncFromExternalChangeAsync());
    }

    private async Task SyncFromExternalChangeAsync()
    {
        // Coalesce overlapping notifications: a change that arrives mid-sync folds into one more pass.
        if (_externalSyncRunning)
        {
            _externalSyncPending = true;
            return;
        }

        _externalSyncRunning = true;
        try
        {
            do
            {
                _externalSyncPending = false;
                await ApplyExternalChangesAsync(CancellationToken.None);
            }
            while (_externalSyncPending && !_disposed);
        }
        catch (Exception exception)
        {
            // A refresh failing is not worth a dialog — the next change, or the next open, corrects it.
            Log.Warn($"MainWindow - external database sync failed. Reason={exception.Message}");
        }
        finally
        {
            _externalSyncRunning = false;
        }
    }

    private async Task ApplyExternalChangesAsync(CancellationToken cancellationToken)
    {
        if (_disposed)
        {
            return;
        }

        // Each step is isolated: a side-panel failure must not stop an external edit reaching an open tab.
        // Folders first: a folder deleted elsewhere falls back to All notes before the list is read in its scope;
        // then the open tabs' folders, so a move made elsewhere moves the tab too.
        await RunSyncStepAsync(() => SyncFoldersAsync(cancellationToken), nameof(SyncFoldersAsync));
        await RunSyncStepAsync(() => RefreshTabFoldersAsync(cancellationToken), nameof(RefreshTabFoldersAsync));
        await RunSyncStepAsync(() => SyncNoteListAsync(cancellationToken), nameof(SyncNoteListAsync));
        await RunSyncStepAsync(() => SyncOpenTabsAsync(cancellationToken), nameof(SyncOpenTabsAsync));

        await RunSyncStepAsync(() => RefreshTemplatesAsync(cancellationToken), nameof(RefreshTemplatesAsync));

        // The active note's quick notes: the MCP server and another copy add and remove them.
        await RunSyncStepAsync(() => QuickNotes.RefreshIfChangedAsync(cancellationToken), nameof(QuickNotes.RefreshIfChangedAsync));

        // The active note's attachments (another process can add and remove them).
        await Attachments.RefreshIfExternallyChangedAsync(cancellationToken);
    }

    /// <summary>Runs one step of the external sync; a failure is logged and the steps after it still run.</summary>
    private async Task RunSyncStepAsync(Func<Task> step, string stepName)
    {
        try
        {
            await step();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.Warn($"MainWindow - external database sync step failed. Step={stepName} Reason={exception.Message}");
        }
    }

    /// <summary>
    /// Renames update their rows in place, so "Load more" pages survive; the board is rebuilt only when the
    /// set of notes changed. The app's own autosave, which merely re-times a note already shown, never churns the list.
    /// </summary>
    private async Task SyncNoteListAsync(CancellationToken cancellationToken)
    {
        var scope = Folders.Scope;
        var summaries = await _notes.SearchPageAsync(SearchTerm, scope, 0, cancellationToken);
        var total = await _notes.CountNotesAsync(SearchTerm, scope, cancellationToken);
        if (!TryApplyExternalTitles(summaries, total))
        {
            await RefreshNotesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Reloads the folder list when another writer changed its folders, names or counts. Every save comes through here,
    /// the shell's own included, and rebuilding an unchanged list would churn the side panel on every keystroke pause.
    /// </summary>
    private async Task SyncFoldersAsync(CancellationToken cancellationToken)
    {
        var listed = await _noteFolders.ListAsync(cancellationToken);
        var shown = Folders.Items.Where(item => item.IsRealFolder).ToList();
        var unchanged = listed.Count == shown.Count
            && listed.Zip(shown).All(pair => pair.First.Id == pair.Second.FolderId
                && string.Equals(pair.First.Name, pair.Second.Name, StringComparison.Ordinal)
                && pair.First.NoteCount == pair.Second.NoteCount);
        if (!unchanged)
        {
            await Folders.LoadAsync(Folders.Scope);
        }
    }

    /// <summary>Pulls an external edit into each open tab, unless the tab has unsaved local changes.</summary>
    private async Task SyncOpenTabsAsync(CancellationToken cancellationToken)
    {
        foreach (var tab in OpenTabs.ToList())
        {
            try
            {
                await tab.ReloadFromDatabaseIfChangedAsync(cancellationToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Log.Warn($"MainWindow - external change could not be reloaded. NoteId={tab.Id} Reason={exception.Message}");
            }
        }
    }

    /// <summary>
    /// Applies external renames to the rows already shown and says whether that was enough. False means the set of
    /// notes changed (a count change, or a note new to the top page) and the board must be rebuilt.
    /// </summary>
    /// <remarks>A pure reorder (a note re-timed by its own autosave) is not a change, so typing never rebuilds the list.</remarks>
    private bool TryApplyExternalTitles(IReadOnlyList<NoteSummary> summaries, int total)
    {
        if (total != TotalNoteCount)
        {
            return false;
        }

        // A lookup, not a dictionary: a row shown twice must not make every later sync throw.
        var shown = Notes.ToLookup(note => note.Id);
        foreach (var summary in summaries)
        {
            if (!shown.Contains(summary.Id))
            {
                return false;
            }
        }

        foreach (var summary in summaries)
        {
            // An open tab's title is the newest there is; the summary may have been read before its last save.
            var title = FindTab(summary.Id)?.Title ?? summary.Title;
            foreach (var row in shown[summary.Id])
            {
                row.ApplyTitle(title);
            }
        }

        return true;
    }

    private DatabaseChangeWatcher? _databaseWatcher;
    private bool _externalSyncRunning;
    private bool _externalSyncPending;
}
