using NotPad.ViewModels;

namespace NotPad.Views;

public partial class NoteEditorView
{
    /// <summary>Said when quick notes cannot go into this tab, instead of the insert silently doing nothing.</summary>
    internal const string QUICK_NOTE_HUGE_FILE_MESSAGE = "Can't insert here: this tab is a large file opened read-only for edits.";

    internal const string QUICK_NOTE_NOT_READY_MESSAGE = "Can't insert here yet: the note is still loading.";

    /// <summary>Quick-note ids whose move into the text is in flight, so a double-trigger can't insert twice.</summary>
    private readonly HashSet<Guid> _quickNotesInserting = [];

    /// <summary>The quick notes panel, for drops that move a jot into the text.</summary>
    internal QuickNotesPanelViewModel? QuickNotes { get; set; }

    internal Task InsertQuickNotesAtCaretAsync(IReadOnlyList<Guid> quickNoteIds)
    {
        var (line, column) = Editor.CaretPosition;
        return InsertQuickNotesAtAsync(line, column, quickNoteIds);
    }

    private async Task InsertQuickNotesAtAsync(long line, int column, IReadOnlyList<Guid> quickNoteIds)
    {
        var quickNotes = QuickNotes;
        if (quickNotes == null || quickNoteIds.Count == 0)
        {
            return;
        }

        if (!CanEdit || _tab is not { IsHugeFile: false } tab)
        {
            ShowStatus?.Invoke(_tab is { IsHugeFile: true } ? QUICK_NOTE_HUGE_FILE_MESSAGE : QUICK_NOTE_NOT_READY_MESSAGE);
            return;
        }

        // Drop ids whose move is already in flight, so a double-trigger (double-click, or a click racing a
        // drop) can't insert the same jots twice while removing their cards once.
        List<Guid> ids = [];
        foreach (var id in quickNoteIds)
        {
            if (_quickNotesInserting.Add(id))
            {
                ids.Add(id);
            }
        }

        if (ids.Count == 0)
        {
            return;
        }

        try
        {
            var block = quickNotes.BuildInsertText(ids);
            if (block.Length == 0)
            {
                return;
            }

            // Capture the jot models BEFORE removing anything, so undo can restore the exact cards/rows.
            var removedModels = quickNotes.ModelsFor(ids);

            var document = tab.EditorDocument;
            column = Math.Clamp(column, 0, document.GetLineLength(line));
            var needsLeadingBreak = column > 0;
            var needsTrailingBreak = column < document.GetLineLength(line);
            var text = (needsLeadingBreak ? "\n" : string.Empty) + block + (needsTrailingBreak ? "\n" : string.Empty);

            // Remove the cards/rows FIRST, then insert synchronously with no await in between: the undo hook
            // only exists after the insert, so there is no window in which a Ctrl+Z can race the removal.
            await quickNotes.RemoveInsertedAsync(ids);

            try
            {
                // One undo step: its undo brings the cards/rows back, its redo removes them again.
                Editor.MoveCaretTo(line, column);
                Editor.InsertWithUndoHook(
                    text,
                    onUndo: () => quickNotes.RestoreForUndo(removedModels),
                    onRedo: () => quickNotes.RemoveForRedo(ids));
            }
            catch
            {
                // The insert failed after the rows were removed — bring the jots back so none are lost.
                quickNotes.RestoreForUndo(removedModels);
                throw;
            }

            FocusEditor();
        }
        finally
        {
            foreach (var id in ids)
            {
                _quickNotesInserting.Remove(id);
            }
        }
    }
}
