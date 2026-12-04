using NotPad.Core.Models;

namespace NotPad.ViewModels;

internal sealed partial class QuickNotesPanelViewModel
{
    public Task EditQuickNoteAsync(Guid quickNoteId, string text) => ExecuteGuardedAsync(
        () => EditCoreAsync(quickNoteId, text),
        nameof(EditQuickNoteAsync));

    /// <summary>
    /// Saves every card still in edit, as Enter would: before the app exits or hides to the tray. The saves run through the
    /// write queue, and the returned task completes when they are done. It never throws.
    /// </summary>
    /// <param name="quiet">
    /// True while the app is closing: a failure is only logged, with no dialog over a window that is going away.
    /// False reports it like any other failed edit.
    /// </param>
    public Task FlushPendingEditsAsync(bool quiet) =>
        Task.WhenAll(
            Items.Where(item => item.IsEditing)
                .ToList()
                .Select(item => quiet ? SaveEditQuietlyAsync(item.Id, item.EditText) : EditQuickNoteAsync(item.Id, item.EditText)));

    private async Task EditCoreAsync(Guid quickNoteId, string text)
    {
        var item = FindItem(quickNoteId);
        if (item == null || NoteId is not { } noteId)
        {
            return;
        }

        // A second Enter while the first save runs would compare against the old text and report a false conflict.
        if (!_savingEdits.Add(quickNoteId))
        {
            return;
        }

        try
        {
            await SaveEditAsync(item, noteId, text);
        }
        finally
        {
            _savingEdits.Remove(quickNoteId);
        }
    }

    // A shutdown boundary, like ExecuteGuardedAsync but with no UI: the failure is logged with the card's id, and the
    // shutdown goes on. Nothing else can be done with it while the app is closing.
    private async Task SaveEditQuietlyAsync(Guid quickNoteId, string text)
    {
        try
        {
            await EditCoreAsync(quickNoteId, text);
        }
        catch (Exception exception)
        {
            Log.Error($"QuickNotes - an edit could not be saved while closing - QuickNoteId={quickNoteId}", exception);
        }
    }

    private async Task SaveEditAsync(QuickNoteItemViewModel item, Guid noteId, string text)
    {
        var trimmed = text.TrimEnd();
        if (trimmed.Length == 0)
        {
            StatusText = EMPTY_EDIT_MESSAGE;
            return;
        }

        StatusText = string.Empty;
        if (string.Equals(trimmed, item.Text, StringComparison.Ordinal))
        {
            item.CancelEditCommand.Execute(null);
            return;
        }

        var editedUtc = DateTime.UtcNow;
        var expectedText = item.Text;
        var saved = false;
        await EnqueueWriteAsync(
            async () => saved = await quickNotes.UpdateTextAsync(item.Id, expectedText, trimmed, editedUtc, CancellationToken.None));
        if (!saved)
        {
            // The card changed or went elsewhere (MCP, another path). The user's words are not thrown away: they
            // become a new card, and the list shows the latest of the old one. Leave edit first, since a refresh
            // never overwrites a card in edit.
            item.CancelEditCommand.Execute(null);
            await AddAsync(noteId, trimmed, CancellationToken.None);
            await ReloadInPlaceAsync(noteId, _loadGeneration, CancellationToken.None);
            StatusText = EDIT_KEPT_AS_NEW_MESSAGE;
            Log.Info($"QuickNotes - edit refused, the card changed elsewhere; kept as a new card - QuickNoteId={item.Id}");
            return;
        }

        var updated = Copy(item.Model);
        updated.Text = trimmed;
        updated.UpdatedUtc = editedUtc;
        item.Apply(updated);
        item.CancelEditCommand.Execute(null);
        RebuildShown();
        Log.Info($"QuickNotes - edited - QuickNoteId={item.Id} Chars={trimmed.Length}");
    }

    /// <summary>A card left in edit when another note loads: its text is saved, or kept as a new card if the card changed.</summary>
    private void SaveAbandonedEdits()
    {
        // A card whose Enter save is running is left to it; saving it here too would duplicate it as a "kept" card.
        foreach (var item in Items.Where(item => item.IsEditing && !_savingEdits.Contains(item.Id)).ToList())
        {
            var model = item.Model;
            var trimmed = item.EditText.TrimEnd();
            if (trimmed.Length == 0 || string.Equals(trimmed, model.Text, StringComparison.Ordinal))
            {
                continue;
            }

            _ = ExecuteGuardedAsync(
                () => EnqueueWriteAsync(
                    async () =>
                    {
                        var now = DateTime.UtcNow;
                        if (await quickNotes.UpdateTextAsync(model.Id, model.Text, trimmed, now, CancellationToken.None))
                        {
                            Log.Info($"QuickNotes - edit saved on leaving the note - QuickNoteId={model.Id} Chars={trimmed.Length}");
                            return;
                        }

                        QuickNote kept = new() { NoteId = model.NoteId, Text = trimmed, CreatedUtc = now };
                        await quickNotes.InsertAsync(kept, CancellationToken.None);
                        Log.Info($"QuickNotes - edit kept as a new card on leaving the note - QuickNoteId={kept.Id} Chars={trimmed.Length}");
                    }),
                nameof(SaveAbandonedEdits));
        }
    }
}
