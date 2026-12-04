using System.Text;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Notes;
using NotPad.Models;
using NotPad.Views.Controls;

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
            ForgetDroppedAttachments(sent + LINE_FEED + Text);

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
        var receipt = await AppendOnceAsync(id, await CopyDroppedAttachmentsAsync(id, body));
        if (receipt.Outcome is NoteWriteOutcome.NoteMissing or NoteWriteOutcome.NotAppendable)
        {
            Log.Warn($"QuickCapture - inbox not writable, resolving it again - NoteId={id} Outcome={receipt.Outcome}");
            inbox.Forget();
            id = await inbox.GetOrCreateAsync(CancellationToken.None);
            receipt = await AppendOnceAsync(id, await CopyDroppedAttachmentsAsync(id, body));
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

        var receipt = await AppendOnceAsync(id, await CopyDroppedAttachmentsAsync(id, body));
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

        var card = await quickNotes.AddAsync(tab.Id, await CopyDroppedAttachmentsAsync(tab.Id, sent), CancellationToken.None);
        return card == null ? null : new LastJot(QuickCaptureTarget.CurrentNote, tab.Id, card.Text, card, sent);
    }

    /// <summary>
    /// Gives <paramref name="noteId"/> its own copy of each dropped tile that <paramref name="text"/> links to and that
    /// belongs to another note, and returns the text with each such link renamed to its copy's name there.
    /// </summary>
    /// <remarks>
    /// Done at send, not at drop, so the copies go to the note the jot actually lands in. A tile that could not be
    /// copied keeps its link as written; the panel has already said why on the status bar.
    /// </remarks>
    private async Task<string> CopyDroppedAttachmentsAsync(Guid noteId, string text)
    {
        if (_droppedAttachments.Count == 0)
        {
            return text;
        }

        var linked = LinkedNames(text);
        var ids = _droppedAttachments.Where(pair => linked.Contains(pair.Value)).Select(pair => pair.Key).ToList();
        var pending = ids.Where(id => !_attachmentCopies.ContainsKey((id, noteId))).ToList();
        if (pending.Count > 0)
        {
            foreach (var (id, name) in await attachments.CopyToNoteAsync(noteId, pending))
            {
                _attachmentCopies[(id, noteId)] = name;
            }
        }

        Dictionary<string, string> renames = new(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var written = _droppedAttachments[id];
            if (_attachmentCopies.TryGetValue((id, noteId), out var name) && !string.Equals(name, written, StringComparison.Ordinal))
            {
                renames[written] = name;
            }
        }

        return renames.Count == 0 ? text : RenameLinks(text, renames);
    }

    /// <summary>Forgets the dropped tiles <paramref name="kept"/> no longer links to; those still linked can be sent again.</summary>
    private void ForgetDroppedAttachments(string kept)
    {
        if (_droppedAttachments.Count == 0)
        {
            return;
        }

        var linked = LinkedNames(kept);
        foreach (var (id, name) in _droppedAttachments.ToList())
        {
            if (!linked.Contains(name))
            {
                _droppedAttachments.Remove(id);
                foreach (var key in _attachmentCopies.Keys.Where(key => key.AttachmentId == id).ToList())
                {
                    _attachmentCopies.Remove(key);
                }
            }
        }
    }

    /// <summary>The attachment names <paramref name="text"/> links to, read as the editor reads them.</summary>
    private static HashSet<string> LinkedNames(string text) =>
        AttachmentLink.Scan(text).Select(link => AttachmentLink.ParseLink(link.Name).Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>Renames the name part of every link in <paramref name="renames"/>, in one pass, keeping any <c>@ time</c>.</summary>
    private static string RenameLinks(string text, IReadOnlyDictionary<string, string> renames)
    {
        StringBuilder builder = new(text.Length);
        var copied = 0;
        foreach (var (start, _, inner) in AttachmentLink.Scan(text))
        {
            var name = AttachmentLink.ParseLink(inner).Name;
            if (!renames.TryGetValue(name, out var renamed))
            {
                continue;
            }

            var at = start + 1 + inner.IndexOf(name, StringComparison.Ordinal);
            builder.Append(text, copied, at - copied).Append(renamed);
            copied = at + name.Length;
        }

        return builder.Append(text, copied, text.Length - copied).ToString();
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
