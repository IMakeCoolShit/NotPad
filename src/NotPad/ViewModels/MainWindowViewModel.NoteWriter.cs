using NotPad.Core.Services;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    /// <summary>
    /// The last append to each note through <see cref="AppendToNoteAsync"/>: its text, and the note's time stamp after a
    /// store append (null after a tab append, whose save time the tab owns). <see cref="RemoveAppendedAsync"/> uses it to
    /// refuse an undo once the note was written after the append, not only once its end stopped matching.
    /// </summary>
    private readonly Dictionary<Guid, (string Appended, DateTime? UpdatedUtc)> _lastAppends = [];

    public NoteTabViewModel? FindOpenTab(Guid noteId) => OpenTabs.FirstOrDefault(tab => tab.Id == noteId);

    public async Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default)
    {
        // Before the tabs are restored, a write to the store would land underneath the Inbox's own tab.
        await WhenInitializedAsync().WaitAsync(cancellationToken);
        var tab = FindOpenTab(noteId);
        if (tab != null)
        {
            if (!tab.CanAppend)
            {
                return new NoteAppendReceipt(NoteWriteOutcome.NotAppendable, string.Empty);
            }

            var appended = tab.AppendText(text);
            _lastAppends[noteId] = (appended, null);

            // Lands now; the tab's own expectation keeps the write conditional on nobody else having written.
            await tab.FlushAsync(cancellationToken);
            return new NoteAppendReceipt(NoteWriteOutcome.AppendedToTab, appended);
        }

        try
        {
            var result = await _notes.AppendAsync(noteId, text, cancellationToken);
            if (!result.Applied)
            {
                return new NoteAppendReceipt(NoteWriteOutcome.NoteMissing, string.Empty);
            }

            _lastAppends[noteId] = (result.Appended, result.UpdatedUtc);
            return new NoteAppendReceipt(NoteWriteOutcome.AppendedToStore, result.Appended);
        }
        catch (InvalidOperationException exception)
        {
            Log.Warn($"MainWindow - append refused, the note is bound to a file - NoteId={noteId} Reason={exception.Message}");
            return new NoteAppendReceipt(NoteWriteOutcome.NotAppendable, string.Empty);
        }
    }

    public async Task<JotUndoOutcome> RemoveAppendedAsync(Guid noteId, string appended, CancellationToken cancellationToken = default)
    {
        await WhenInitializedAsync().WaitAsync(cancellationToken);
        var tab = FindOpenTab(noteId);
        if (tab != null)
        {
            if (!tab.CanAppend)
            {
                return JotUndoOutcome.NotWritable;
            }

            if (!tab.TryRemoveAppended(appended))
            {
                return JotUndoOutcome.Changed;
            }

            await tab.FlushAsync(cancellationToken);
            return JotUndoOutcome.Removed;
        }

        // A later append to the same note (another jot, a card sent there) means this one is no longer last.
        DateTime? expectedUpdatedUtc = null;
        if (_lastAppends.TryGetValue(noteId, out var last))
        {
            if (!string.Equals(last.Appended, appended, StringComparison.Ordinal))
            {
                Log.Info($"MainWindow - appended text not taken back, another append followed it - NoteId={noteId}");
                return JotUndoOutcome.Changed;
            }

            expectedUpdatedUtc = last.UpdatedUtc;
        }

        var result = await _notes.RemoveTrailingTextAsync(noteId, appended, expectedUpdatedUtc, cancellationToken);
        if (result.Outcome == RewriteOutcome.Applied)
        {
            _lastAppends.Remove(noteId);
        }

        var outcome = result.Outcome switch
        {
            RewriteOutcome.Applied => JotUndoOutcome.Removed,
            RewriteOutcome.NoteMissing => JotUndoOutcome.NoteMissing,
            RewriteOutcome.LinkedFile or RewriteOutcome.TooLargeToKeep => JotUndoOutcome.NotWritable,
            _ => JotUndoOutcome.Changed
        };

        Log.Info($"MainWindow - appended text taken back - NoteId={noteId} Rewrite={result.Outcome} Outcome={outcome}");
        return outcome;
    }
}
