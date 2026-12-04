using System.Text;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Notes;
using NotPad.Models;

namespace NotPad.ViewModels;

internal sealed partial class QuickCaptureViewModel
{
    [RelayCommand]
    private Task CommitAsync() => ExecuteGuardedAsync(() => CommitCoreAsync(close: false), nameof(CommitAsync));

    [RelayCommand]
    private Task CommitAndCloseAsync() => ExecuteGuardedAsync(() => CommitCoreAsync(close: true), nameof(CommitAndCloseAsync));

    [RelayCommand]
    private Task UndoLastJotAsync() => ExecuteGuardedAsync(
        async () =>
        {
            await _commitGate.WaitAsync();
            try
            {
                var jot = _lastJot;
                if (jot == null)
                {
                    return;
                }

                ExpireLastJot();

                // A busy tab or a failed write is worth another try; only a final answer uses the undo up.
                var settled = false;
                try
                {
                    bool removed;
                    if (jot.Card is { } card)
                    {
                        removed = await quickNotes.UndoAddAsync(card, CancellationToken.None);
                        StatusText = removed ? UNDO_REMOVED : UNDO_CHANGED;
                        settled = true;
                    }
                    else
                    {
                        var outcome = await writer.RemoveAppendedAsync(jot.NoteId, jot.Appended, CancellationToken.None);
                        removed = outcome == JotUndoOutcome.Removed;
                        settled = outcome != JotUndoOutcome.NotWritable;
                        StatusText = outcome switch
                        {
                            JotUndoOutcome.Removed => UNDO_REMOVED,
                            JotUndoOutcome.NoteMissing => UNDO_NOTE_MISSING,
                            JotUndoOutcome.NotWritable => UNDO_NOT_WRITABLE,
                            _ => UNDO_CHANGED
                        };
                    }

                    Log.Info($"QuickCapture - last jot undone - NoteId={jot.NoteId} Target={jot.Target} Removed={removed}");

                    // Undo gives the jot back for editing, in front of anything typed since, so it is never only in history.
                    if (removed)
                    {
                        Text = Text.Length == 0 ? jot.Sent : jot.Sent + LINE_FEED + Text;
                    }
                }
                finally
                {
                    if (!settled)
                    {
                        _lastJot = jot;
                        CanUndoLastJot = true;
                    }
                }
            }
            finally
            {
                _commitGate.Release();
            }
        },
        nameof(UndoLastJotAsync));

    /// <summary>Sends the jot. The text leaves the box before the first await, and comes back in front if the send fails.</summary>
    private async Task CommitCoreAsync(bool close)
    {
        await _commitGate.WaitAsync();
        var sent = string.Empty;
        var sentOk = false;
        var hideCountAtSend = _hideCount;
        try
        {
            if (!HasTarget)
            {
                return;
            }

            sent = Text.TrimEnd();
            if (sent.Length == 0)
            {
                return;
            }

            // Synchronously, before any await: keys typed from here on belong to the next jot. Until the note has it, the
            // jot is kept in every draft write, so a crash or an exit mid-send loses nothing.
            _inFlight = sent;
            Text = string.Empty;

            var target = Target;
            var body = target != QuickCaptureTarget.CurrentNote && preferences.Current.StampJots ? Stamp(sent) : sent;
            var jot = target switch
            {
                QuickCaptureTarget.CurrentNote => await AddCardAsync(sent),
                QuickCaptureTarget.Note => await AppendToPickedNoteAsync(body, sent),
                _ => await AppendToInboxAsync(body, sent)
            };

            if (jot == null)
            {
                return;
            }

            sentOk = true;
            _inFlight = null;
            _draftDirty = true;

            // Undo is offered only right after a send the user is still looking at; a hide meanwhile already moved on.
            if (_hideCount == hideCountAtSend)
            {
                _lastJot = jot;
                CanUndoLastJot = true;
            }
            StatusText = ADDED_PREFIX + TargetTitle + ADDED_SUFFIX;
            await FlushDraftAsync();
            if (close)
            {
                CloseRequested?.Invoke(this, true);
            }
        }
        finally
        {
            _inFlight = null;
            if (!sentOk && sent.Length > 0)
            {
                // The sent text first, then anything typed while it was in flight.
                Text = Text.Length > 0 ? sent + LINE_FEED + Text : sent;
            }

            _commitGate.Release();
        }
    }

    /// <summary>Appends to the inbox; once more after re-resolving it when it was deleted or bound to a file meanwhile.</summary>
    /// <exception cref="InvalidOperationException">The inbox could not be written even after re-resolving it.</exception>
    private async Task<LastJot> AppendToInboxAsync(string body, string sent)
    {
        var id = await inbox.GetOrCreateAsync(CancellationToken.None);
        var receipt = await AppendOnceAsync(id, body);
        if (receipt.Outcome is NoteWriteOutcome.NoteMissing or NoteWriteOutcome.NotAppendable)
        {
            Log.Warn($"QuickCapture - inbox not writable, resolving it again - NoteId={id} Outcome={receipt.Outcome}");
            inbox.Forget();
            id = await inbox.GetOrCreateAsync(CancellationToken.None);
            receipt = await AppendOnceAsync(id, body);
        }

        if (receipt.Outcome is NoteWriteOutcome.NoteMissing or NoteWriteOutcome.NotAppendable)
        {
            throw new InvalidOperationException("The inbox note could not be written.");
        }

        Log.Info($"QuickCapture - added to inbox - NoteId={id} Outcome={receipt.Outcome} Chars={body.Length}");
        return new LastJot(QuickCaptureTarget.Inbox, id, receipt.Appended, Card: null, sent);
    }

    /// <summary>Appends to the picked note. A note that is gone or bound to a file is a refusal, said in the box.</summary>
    private async Task<LastJot?> AppendToPickedNoteAsync(string body, string sent)
    {
        if (_targetNoteId is not { } id)
        {
            return null;
        }

        var receipt = await AppendOnceAsync(id, body);
        if (receipt.Outcome is NoteWriteOutcome.NoteMissing or NoteWriteOutcome.NotAppendable)
        {
            Log.Warn($"QuickCapture - picked note refused the jot - NoteId={id} Outcome={receipt.Outcome}");
            if (receipt.Outcome == NoteWriteOutcome.NoteMissing)
            {
                HasTarget = false;
                await preferences.UpdateAsync(current => current.RecentTargets.RemoveAll(recent => recent.NoteId == id));
            }

            StatusText = NOTE_GONE;
            return null;
        }

        var title = TargetTitle;
        await preferences.UpdateAsync(current =>
        {
            current.RecentTargets.RemoveAll(recent => recent.NoteId == id);
            current.RecentTargets.Insert(0, new RecentTarget { NoteId = id, Title = title });
        });

        Log.Info($"QuickCapture - added to a picked note - NoteId={id} Outcome={receipt.Outcome} Chars={body.Length}");
        return new LastJot(QuickCaptureTarget.Note, id, receipt.Appended, Card: null, sent);
    }

    private async Task<LastJot?> AddCardAsync(string sent)
    {
        var tab = selectedTab();
        if (tab == null)
        {
            HasTarget = false;
            return null;
        }

        var card = await quickNotes.AddAsync(tab.Id, sent, CancellationToken.None);
        return card == null ? null : new LastJot(QuickCaptureTarget.CurrentNote, tab.Id, card.Text, card, sent);
    }

    private async Task<NoteAppendReceipt> AppendOnceAsync(Guid id, string text)
    {
        try
        {
            return await writer.AppendToNoteAsync(id, text, CancellationToken.None);
        }
        catch (InvalidOperationException exception)
        {
            // The store refuses an append to a note bound to a file; the caller replaces or refuses that target.
            Log.Warn($"QuickCapture - a note refused the append - NoteId={id} Error={exception.GetType().Name}");
            return new NoteAppendReceipt(NoteWriteOutcome.NotAppendable, string.Empty);
        }
    }

    /// <summary>Each non-blank line gets the F5 stamp in front, so a scanned Inbox says when every line was written.</summary>
    private static string Stamp(string text)
    {
        var prefix = DateTimeStamp.Now() + STAMP_SEPARATOR;
        var lines = text.Split(LINE_FEED);
        StringBuilder builder = new(text.Length + (prefix.Length * lines.Length));
        for (var i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(LINE_FEED);
            }

            if (!string.IsNullOrWhiteSpace(lines[i]))
            {
                builder.Append(prefix);
            }

            builder.Append(lines[i]);
        }

        return builder.ToString();
    }
}
