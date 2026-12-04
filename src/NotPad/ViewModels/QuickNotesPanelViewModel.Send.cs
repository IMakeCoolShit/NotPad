namespace NotPad.ViewModels;

internal sealed partial class QuickNotesPanelViewModel
{
    public Task SendToNoteAsync(Guid quickNoteId) => ExecuteGuardedAsync(
        async () =>
        {
            if (Host is not { } host)
            {
                WarnHostMissing(nameof(SendToNoteAsync));
                return;
            }

            StatusText = string.Empty;
            CloseActivePicker();
            _sendIds = ResolveDragIds(quickNoteId);

            var picker = host.CreatePicker();
            picker.Picked += OnPickerPicked;
            picker.Cancelled += OnPickerCancelled;
            ActivePicker = picker;

            // No fixed rows: the panel's cards already sit beside a note, so the query does the choosing.
            await picker.OpenAsync([]);
        },
        nameof(SendToNoteAsync));

    public Task MoveToNewNoteAsync(Guid quickNoteId) => ExecuteGuardedAsync(
        async () =>
        {
            if (Host is not { } host)
            {
                WarnHostMissing(nameof(MoveToNewNoteAsync));
                return;
            }

            var ids = ResolveDragIds(quickNoteId);
            var text = BuildInsertText(ids);
            if (text.Length == 0)
            {
                return;
            }

            var noteId = await host.CreateNoteAsync(text, CancellationToken.None);
            await quickNotes.DeleteAsync(ids, CancellationToken.None);
            RemoveItems(ids);
            Log.Info($"QuickNotes - moved to a new note - NoteId={noteId} Count={ids.Count}");
            await host.OpenNoteAsync(noteId);
        },
        nameof(MoveToNewNoteAsync));

    private void OnPickerPicked(object? sender, NotePickerItemViewModel picked)
    {
        var ids = _sendIds;
        CloseActivePicker();
        if (picked.NoteId is { } target)
        {
            PendingSend = ExecuteGuardedAsync(() => SendCoreAsync(ids, target), nameof(SendToNoteAsync));
        }
    }

    private void OnPickerCancelled(object? sender, EventArgs e) => CloseActivePicker();

    private async Task SendCoreAsync(IReadOnlyList<Guid> ids, Guid targetNoteId)
    {
        var text = BuildInsertText(ids);
        if (Host is not { } host || text.Length == 0)
        {
            return;
        }

        var receipt = await host.AppendToNoteAsync(targetNoteId, text, CancellationToken.None);
        if (receipt.Outcome is not (NoteWriteOutcome.AppendedToTab or NoteWriteOutcome.AppendedToStore))
        {
            StatusText = receipt.Outcome switch
            {
                NoteWriteOutcome.NoteMissing => SEND_NOTE_MISSING_MESSAGE,
                NoteWriteOutcome.NotAppendable => SEND_NOT_APPENDABLE_MESSAGE,
                _ => SEND_FAILED_MESSAGE
            };
            Log.Warn($"QuickNotes - send to note refused - NoteId={targetNoteId} Outcome={receipt.Outcome}");
            return;
        }

        await quickNotes.DeleteAsync(ids, CancellationToken.None);
        RemoveItems(ids);
        host.ShowStatus(SENT_MESSAGE);
        Log.Info($"QuickNotes - sent to note - NoteId={targetNoteId} Count={ids.Count} Outcome={receipt.Outcome}");
    }

    private void CloseActivePicker()
    {
        if (ActivePicker is not { } picker)
        {
            return;
        }

        // Unhooked before it is cancelled, so its Cancelled event does not come back here.
        picker.Picked -= OnPickerPicked;
        picker.Cancelled -= OnPickerCancelled;
        ActivePicker = null;
        if (picker.IsOpen)
        {
            picker.CancelCommand.Execute(null);
        }
    }

    private void WarnHostMissing(string operation) =>
        Log.Warn($"QuickNotes - host not attached, nothing done - Operation={operation}");
}
