using System.Globalization;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Core.Storage;

namespace NotPad.Core.Sync;

internal sealed partial class FolderSyncService
{
    private async Task RemoveOrphanAsync(SyncFileState orphan, SyncPass pass, CancellationToken cancellationToken)
    {
        var full = SyncFolderValidator.ResolveInside(pass.Root, orphan.RelativePath);
        if (full == null)
        {
            log.Warn($"FolderSyncService - mapping points outside the sync folder; forgotten, nothing deleted - NoteId={orphan.NoteId}");
            await state.DeleteAsync(orphan.NoteId, pass.FolderKey, cancellationToken);
            return;
        }

        if (orphan.Adopted)
        {
            // The user's own file, mapped because it already held the note's text: never sync's to delete.
            log.Info($"FolderSyncService - file of a deleted note was adopted, not written by sync; kept - NoteId={orphan.NoteId}");
            await state.DeleteAsync(orphan.NoteId, pass.FolderKey, cancellationToken);
            return;
        }

        if (await noteRows.FindByLinkedPathAsync(full, cancellationToken) != null)
        {
            log.Info($"FolderSyncService - file of a deleted note is open as another note's file; kept - NoteId={orphan.NoteId}");
            await state.DeleteAsync(orphan.NoteId, pass.FolderKey, cancellationToken);
            return;
        }

        try
        {
            if (!File.Exists(full))
            {
                log.Info($"FolderSyncService - file of a deleted note already gone - NoteId={orphan.NoteId}");
            }
            else if (DeleteIfUnchanged(full, orphan.SyncedHash))
            {
                pass.Deleted++;
                log.Info($"FolderSyncService - file of a deleted note removed - NoteId={orphan.NoteId}");
            }
            else
            {
                log.Info($"FolderSyncService - file of a deleted note changed since the last sync; kept - NoteId={orphan.NoteId}");
            }
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            pass.Errors++;
            log.Warn($"FolderSyncService - file of a deleted note could not be checked; retried next pass - NoteId={orphan.NoteId} Error={exception.GetType().Name}");
            return;
        }

        await state.DeleteAsync(orphan.NoteId, pass.FolderKey, cancellationToken);
    }

    /// <summary>Deletes the file only while it still hashes to <paramref name="syncedHash"/>; no one can write to it meanwhile.</summary>
    private static bool DeleteIfUnchanged(string full, long syncedHash)
    {
        // Held until the method returns, so the delete below happens while no writer can open the file.
        using FileStream stream = new(full, FileMode.Open, FileAccess.Read, FileShare.Delete);
        if (stream.Length > AppConstants.MAX_SYNC_FILE_BYTES)
        {
            return false;
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (ContentHash.OfFileBytes(bytes) != syncedHash)
        {
            return false;
        }

        File.Delete(full);   // allowed by FileShare.Delete
        return true;
    }

    private async Task SyncNoteGuardedAsync(Guid noteId, SyncRowWithNote? row, SyncPass pass, CancellationToken cancellationToken)
    {
        try
        {
            if (row != null && !NeedsAttention(row, pass))
            {
                return;
            }

            pass.Processed.Add(noteId);
            await SyncNoteAsync(noteId, pass, cancellationToken);
        }
        catch (Exception exception) when (ExceptionFilters.IsFileAccessFailure(exception))
        {
            pass.Errors++;
            log.Warn($"FolderSyncService - note left for the next pass after a file error - NoteId={noteId} Error={exception.GetType().Name}");
        }
    }

    /// <summary>
    /// A mapped file needs a look when it was touched outside the app or is not in its note's folder. A title that no
    /// longer fits the name is not looked for here: a note-side rename comes through the changed-notes list.
    /// </summary>
    private static bool NeedsAttention(SyncRowWithNote row, SyncPass pass)
    {
        var full = SyncFolderValidator.ResolveInside(pass.Root, row.State.RelativePath);
        if (full == null)
        {
            return true;
        }

        FileInfo info = new(full);
        if (!info.Exists || info.Length != row.State.FileLength || info.LastWriteTimeUtc != row.State.FileMtimeUtc)
        {
            return true;
        }

        return !IsInFolder(row.State.RelativePath, SegmentFor(row.FolderId, pass));
    }

    private static bool IsInFolder(string relativePath, string? segment) =>
        string.Equals(Path.GetDirectoryName(relativePath) ?? string.Empty, segment ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    private static bool FitsTitle(string relativePath, string title, Guid noteId) =>
        SyncFileNamer.IsNameFor(Path.GetFileName(relativePath), title, noteId);

    private static string? SegmentFor(Guid? folderId, SyncPass pass) =>
        folderId is { } id && pass.FolderNames.TryGetValue(id, out var name) ? SyncFileNamer.FolderSegment(name) : null;

    private async Task SyncNoteAsync(Guid noteId, SyncPass pass, CancellationToken cancellationToken)
    {
        var note = await noteRows.GetAsync(noteId, cancellationToken);
        if (note == null)
        {
            return;   // deleted since it was listed: the orphan step handles its file next pass
        }

        var row = await state.GetAsync(noteId, pass.FolderKey, cancellationToken);
        if (note.LinkedFilePath != null)
        {
            if (row != null)
            {
                await state.DeleteAsync(noteId, pass.FolderKey, cancellationToken);
                log.Info($"FolderSyncService - note is linked to a file; mapping dropped, mirrored file kept - NoteId={noteId}");
            }

            return;
        }

        var segment = SegmentFor(note.FolderId, pass);
        var relative = row?.RelativePath
            ?? await SyncFileNamer.ChooseAsync(pass.Root, pass.FolderKey, segment, note.Title, noteId, requireFreeOnDisk: false, state, cancellationToken);

        for (var attempt = 1; attempt <= DECISION_ATTEMPTS; attempt++)
        {
            var full = SyncFolderValidator.ResolveInside(pass.Root, relative);
            if (full == null)
            {
                pass.Errors++;
                log.Warn($"FolderSyncService - mapping points outside the sync folder; forgotten, nothing written - NoteId={noteId}");
                await state.DeleteAsync(noteId, pass.FolderKey, cancellationToken);
                return;
            }

            if (row != null && await noteRows.FindByLinkedPathAsync(full, cancellationToken) != null)
            {
                // Another note was bound to the mirrored file: it is that note's now, so sync lets go rather than write,
                // move or delete it. The next pass mirrors this note under a new name.
                await state.DeleteAsync(noteId, pass.FolderKey, cancellationToken);
                log.Info($"FolderSyncService - mirrored file is open as another note's file; mapping dropped, file kept - NoteId={noteId}");
                return;
            }

            var file = await ReadFileAsync(full, cancellationToken);
            if (file.TooLarge)
            {
                pass.Skipped++;
                pass.Unsyncable++;
                log.Warn($"FolderSyncService - file too large to sync; left untouched - NoteId={noteId} Bytes={file.Length}");
                return;
            }

            var action = SyncDecision.Decide(row != null, row?.SyncedHash ?? 0, ContentHash.Of(note.Content), file.Exists, file.Hash);
            if (action == SyncAction.AdoptExisting && row == null && await noteRows.FindByLinkedPathAsync(full, cancellationToken) != null)
            {
                // Another note is bound to that very file; mapping it here would let sync write over it or delete it.
                action = SyncAction.CreateUnderNewName;
            }

            if (action == SyncAction.CreateUnderNewName)
            {
                // A stranger's file holds the name: leave it be and decide afresh against a name free on disk too.
                relative = await SyncFileNamer.ChooseAsync(
                    pass.Root, pass.FolderKey, segment, note.Title, noteId, requireFreeOnDisk: true, state, cancellationToken);
                continue;
            }

            if (await ApplyAsync(action, note, row, relative, full, file, segment, pass, cancellationToken))
            {
                return;
            }
        }

        pass.Skipped++;
        log.Info($"FolderSyncService - file kept changing during the pass; left for the next one - NoteId={noteId}");
    }

    /// <summary>Carries out one decision. False when the file changed under it and the note must be decided again.</summary>
    private async Task<bool> ApplyAsync(
        SyncAction action,
        Note note,
        SyncFileState? row,
        string relative,
        string full,
        FileSnapshot file,
        string? segment,
        SyncPass pass,
        CancellationToken cancellationToken)
    {
        switch (action)
        {
            case SyncAction.WriteOurs:
            case SyncAction.RecreateFile:
            case SyncAction.CreateFile:
                return await WriteOursAsync(note, relative, full, file, pass, cancellationToken);

            case SyncAction.ImportTheirs:
                return await ImportTheirsAsync(note, relative, full, file, pass, cancellationToken);

            case SyncAction.Conflict:
                return await ResolveConflictAsync(note, relative, full, file, pass, cancellationToken);

            case SyncAction.AdoptExisting:
                // Without a row the file predates this mapping: the user's, so it is marked and never deleted by sync.
                await state.UpsertAsync(
                    new SyncFileState(
                        note.Id, pass.FolderKey, relative, ContentHash.Of(note.Content), note.UpdatedUtc, file.Length, file.MtimeUtc, Adopted: row == null),
                    cancellationToken);
                return true;

            case SyncAction.UpToDate:
                await KeepOrMoveAsync(note, row!, full, file, segment, pass, cancellationToken);
                return true;

            default:
                throw new InvalidOperationException($"Unhandled sync action {action}.");
        }
    }

    private async Task<bool> WriteOursAsync(Note note, string relative, string full, FileSnapshot expected, SyncPass pass, CancellationToken cancellationToken)
    {
        if (!EnsureParentDirectory(full, pass))
        {
            return true;
        }

        // Last look before overwriting: a file edited since it was read is decided again, never written over.
        var current = await ReadFileAsync(full, cancellationToken);
        if (!current.SameContentAs(expected))
        {
            return false;
        }

        // The swap keeps what it replaced: an edit that landed after the re-check above is caught here, not lost.
        var replaced = Path.Combine(
            Path.GetDirectoryName(full)!,
            string.Format(CultureInfo.InvariantCulture, REPLACED_FILE_FORMAT, Path.GetFileName(full), Guid.NewGuid()));
        if (await AtomicFile.WriteAllTextKeepingReplacedAsync(full, note.Content, _writeEncoding, replaced, cancellationToken))
        {
            await KeepReplacedIfChangedAsync(note, relative, expected, replaced, pass, cancellationToken);
        }

        // A title the name no longer fits leaves the note unagreed (default never matches), so the next pass renames
        // the file. Only a note-side change does that: an import records the note's time, and its title change stays.
        var agreedUtc = FitsTitle(relative, note.Title, note.Id) ? note.UpdatedUtc : default;

        // Read back, stat first: an edit landing after the write is never recorded as ours. A length no file has
        // makes the next pass look at the file and decide afresh.
        var oursHash = ContentHash.Of(note.Content);
        var written = await ReadFileAsync(full, cancellationToken);
        var settled = written.Exists && !written.TooLarge && written.Hash == oursHash;
        await RecordAsync(
            note.Id, pass, relative, oursHash, agreedUtc, settled ? written.Length : UNSETTLED_FILE_LENGTH, written.MtimeUtc, cancellationToken);
        pass.Written++;
        return true;
    }

    /// <summary>Imports the file into the note. False when the file changed under a fallback write and must be decided again.</summary>
    private async Task<bool> ImportTheirsAsync(
        Note note, string relative, string full, FileSnapshot file, SyncPass pass, CancellationToken cancellationToken)
    {
        if (IsNoteBeingEdited?.Invoke(note.Id) == true)
        {
            pass.Skipped++;
            log.Info($"FolderSyncService - note has unsaved edits; import deferred - NoteId={note.Id}");
            return true;
        }

        if (!TryDecode(file.Bytes!, out var text))
        {
            pass.Skipped++;
            pass.Unsyncable++;
            log.Warn($"FolderSyncService - file is not valid UTF-8; not imported, left untouched - NoteId={note.Id}");
            return true;
        }

        var result = await notes.TryRewriteAsync(
            note.Id,
            text,
            LineFunctionCodec.Remap(note.Content, note.LineFunctions, text),
            note.UpdatedUtc,
            NoteVersionReason.BeforeSyncImport,
            cancellationToken);
        switch (result.Outcome)
        {
            case RewriteOutcome.Applied:
                await RecordAsync(note.Id, pass, relative, file.Hash, result.UpdatedUtc, file.Length, file.MtimeUtc, cancellationToken);
                pass.Imported++;
                log.Info($"FolderSyncService - file imported into note - NoteId={note.Id}");
                break;

            case RewriteOutcome.NothingToChange:
                // The file is the agreed base now; if the note still differs, the next pass writes it out.
                await RecordAsync(note.Id, pass, relative, file.Hash, note.UpdatedUtc, file.Length, file.MtimeUtc, cancellationToken);
                break;

            case RewriteOutcome.Stale:
                pass.Skipped++;
                log.Info($"FolderSyncService - note changed during import; decided again next pass - NoteId={note.Id}");
                break;

            case RewriteOutcome.NoteMissing:
                break;

            case RewriteOutcome.TooLargeToKeep:
                // The note's text could not be kept as a version, so it must not be replaced. Keep both sides as a
                // conflict instead: the file's text goes to the two conflict copies and the note is written out.
                log.Warn($"FolderSyncService - note too large to keep a version of; file kept as a conflict copy instead - NoteId={note.Id}");
                return await ResolveConflictAsync(note, relative, full, file, pass, cancellationToken);

            case RewriteOutcome.LinkedFile:
                // Not reached by the pass, which skips linked notes; refused by the store all the same.
                pass.Skipped++;
                log.Info($"FolderSyncService - note is linked to a file; not imported - NoteId={note.Id}");
                break;

            default:
                throw new InvalidOperationException($"Unhandled rewrite outcome {result.Outcome}.");
        }

        return true;
    }

    private async Task<bool> ResolveConflictAsync(Note note, string relative, string full, FileSnapshot file, SyncPass pass, CancellationToken cancellationToken)
    {
        if (!IsRootPresent(pass))
        {
            return true;
        }

        if (_preservedConflicts.Contains((note.Id, file.Hash)))
        {
            // This exact text is already in both conflict folders: only the main write is still owed.
            log.Info($"FolderSyncService - conflict already copied this session; retrying the write only - NoteId={note.Id}");
            return await WriteOursAsync(note, relative, full, file, pass, cancellationToken);
        }

        // Both copies before the main file is touched: a failure here throws and leaves the file as it was.
        await PreserveTheirsAsync(note.Id, relative, file.Bytes!, pass, cancellationToken);
        _preservedConflicts.Add((note.Id, file.Hash));
        log.Warn($"FolderSyncService - both sides changed; file copied twice, note kept and written - NoteId={note.Id}");

        return await WriteOursAsync(note, relative, full, file, pass, cancellationToken);
    }

    /// <summary>Writes the file's text into both conflict folders and counts a conflict.</summary>
    private async Task PreserveTheirsAsync(Guid noteId, string relative, byte[] bytes, SyncPass pass, CancellationToken cancellationToken)
    {
        var stamp = NowUtc.ToString(AppConstants.SYNC_CONFLICT_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);
        var extension = AppConstants.SYNC_FILE_EXTENSION;

        var syncConflicts = Path.Combine(pass.Root, AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME);
        Directory.CreateDirectory(syncConflicts);
        var syncCopy = UniquePath(syncConflicts, string.Format(
            CultureInfo.InvariantCulture, CONFLICT_COPY_FORMAT, Path.GetFileNameWithoutExtension(relative), stamp, extension));

        Directory.CreateDirectory(paths.ConflictsDirectory);
        var dataCopy = UniquePath(paths.ConflictsDirectory, string.Format(
            CultureInfo.InvariantCulture, DATA_CONFLICT_COPY_FORMAT, noteId, stamp, extension));

        await WriteNewFileAsync(syncCopy, bytes, cancellationToken);
        await WriteNewFileAsync(dataCopy, bytes, cancellationToken);

        pass.Conflicts++;
        pass.LastConflictPath = syncCopy;
    }

    /// <summary>
    /// Checks the file a write just swapped out. The pass's own bytes are deleted; anything else was written by
    /// someone else between the re-check and the swap, and is kept as a conflict copy.
    /// </summary>
    private async Task KeepReplacedIfChangedAsync(
        Note note, string relative, FileSnapshot expected, string replaced, SyncPass pass, CancellationToken cancellationToken)
    {
        var previous = await ReadFileAsync(replaced, cancellationToken);
        if (previous.Exists && !previous.TooLarge && expected.Exists && !expected.TooLarge && previous.Hash == expected.Hash)
        {
            AtomicFile.TryDelete(replaced);
            return;
        }

        if (previous.TooLarge)
        {
            // Too large to copy through memory: move it, as it is, into the sync folder's conflict folder.
            var syncConflicts = Path.Combine(pass.Root, AppConstants.SYNC_CONFLICTS_DIRECTORY_NAME);
            Directory.CreateDirectory(syncConflicts);
            var stamp = NowUtc.ToString(AppConstants.SYNC_CONFLICT_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);
            var target = UniquePath(syncConflicts, string.Format(
                CultureInfo.InvariantCulture, CONFLICT_COPY_FORMAT, Path.GetFileNameWithoutExtension(relative), stamp, AppConstants.SYNC_FILE_EXTENSION));
            File.Move(replaced, target);
            pass.Conflicts++;
            pass.LastConflictPath = target;
        }
        else if (previous.Exists)
        {
            await PreserveTheirsAsync(note.Id, relative, previous.Bytes!, pass, cancellationToken);
            AtomicFile.TryDelete(replaced);
        }

        log.Warn($"FolderSyncService - file changed during the write; the replaced text kept as a conflict copy - NoteId={note.Id}");
    }

    private async Task KeepOrMoveAsync(
        Note note, SyncFileState row, string full, FileSnapshot file, string? segment, SyncPass pass, CancellationToken cancellationToken)
    {
        // A name is followed only after a note-side change: an imported first line retitles the note, and moving the
        // file then would pull it from under the editor that wrote it.
        var noteChanged = row.SyncedUpdatedUtc != note.UpdatedUtc;
        if (!IsInFolder(row.RelativePath, segment) || (noteChanged && !FitsTitle(row.RelativePath, note.Title, note.Id)))
        {
            // UpToDate means the file still holds exactly what sync last wrote, so moving it loses nothing.
            var target = await SyncFileNamer.ChooseAsync(
                pass.Root, pass.FolderKey, segment, note.Title, note.Id, requireFreeOnDisk: true, state, cancellationToken);
            var targetFull = SyncFolderValidator.ResolveInside(pass.Root, target);
            if (targetFull != null && EnsureParentDirectory(targetFull, pass))
            {
                File.Move(full, targetFull, overwrite: false);

                // The stat read with the bytes, not a fresh one: a move keeps the time, and an edit after the move must
                // still show as one.
                await RecordAsync(note.Id, pass, target, row.SyncedHash, note.UpdatedUtc, file.Length, file.MtimeUtc, cancellationToken);
                pass.Renamed++;
                log.Info($"FolderSyncService - unchanged file moved to follow its note - NoteId={note.Id}");
            }

            return;   // not moved: left unagreed, so the next pass tries again
        }

        if (row.SyncedUpdatedUtc != note.UpdatedUtc || row.FileLength != file.Length || row.FileMtimeUtc != file.MtimeUtc)
        {
            await RecordAsync(note.Id, pass, row.RelativePath, row.SyncedHash, note.UpdatedUtc, file.Length, file.MtimeUtc, cancellationToken);
        }
    }

    private Task RecordAsync(
        Guid noteId, SyncPass pass, string relative, long hash, DateTime updatedUtc, long length, DateTime mtimeUtc, CancellationToken cancellationToken) =>
        state.UpsertAsync(new SyncFileState(noteId, pass.FolderKey, relative, hash, updatedUtc, length, mtimeUtc), cancellationToken);

    /// <summary>Creates the note's directory under the sync folder, but only while the sync folder itself exists.</summary>
    private bool EnsureParentDirectory(string full, SyncPass pass)
    {
        if (!IsRootPresent(pass))
        {
            return false;
        }

        var parent = Path.GetDirectoryName(full);
        if (parent != null && !Directory.Exists(parent))
        {
            Directory.CreateDirectory(parent);
        }

        return true;
    }
}
