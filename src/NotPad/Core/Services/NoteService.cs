using System.Globalization;
using System.Text;
using NotPad.Core.Data;
using NotPad.Core.Models;
using NotPad.Core.Notes;
using NotPad.Core.Storage;

namespace NotPad.Core.Services;

/// <summary>Note use cases: creation, opening files, autosave, tab state and deletion.</summary>
/// <remarks>
/// <para>
/// <b><see cref="DeleteAsync"/> is the method to read carefully.</b> Its ordering is chosen so
/// that a process death at any point leaves a recoverable state: file names are captured before
/// anything is removed, the database delete is the commit point, and the files go last. If the
/// process dies between the row delete and the file delete, the result is orphan files with no
/// rows — harmless, invisible, and quarantined by the startup sweep. The opposite order would
/// leave rows pointing at files that no longer exist, which is a broken tile in the user's face.
/// </para>
/// <para>
/// <b><see cref="SaveContentAsync(Guid, string, int, DateTime, CancellationToken)"/> is the second
/// one.</b> It is the only write in the
/// application that can lose a race with another process, and losing it silently would discard
/// the user's typing. It therefore states what it expected, checks whether the write landed, and
/// keeps the buffer on disk when it did not.
/// </para>
/// <para>
/// It also owns automatic titles: it derives the title from the body and the store writes it in
/// the same statement while the row is automatic.
/// </para>
/// <para>
/// <b>Version history is maintained here, so every writer gets it alike.</b>
/// Every body write asks the store to keep the pre-image (throttled for autosave, forced before any
/// whole-body rewrite the user did not type).
/// </para>
/// </remarks>
internal sealed class NoteService(
    INoteRepository noteRepository,
    IAttachmentRepository attachmentRepository,
    IQuickNoteRepository quickNoteRepository,
    IAttachmentFileStore fileStore,
    IAppPaths paths,
    LanguageCatalog languages,
    ILogSink log,
    INoteVersionRepository noteVersions,
    TimeProvider time) : INoteService
{
    /// <summary>Timestamp component of a conflict file's name. Sortable, and legal on Windows.</summary>
    private const string CONFLICT_TIMESTAMP_FORMAT = "yyyyMMdd-HHmmss-fff";

    private const string CONFLICT_FILE_EXTENSION = ".txt";

    /// <summary>Name suffix of the file holding the text the losing save would otherwise overwrite next time.</summary>
    private const string CONFLICT_STORED_COPY_SUFFIX = "-stored";

    /// <summary>Name suffix of the file holding a buffer the database could not take before the application closed.</summary>
    private const string UNSAVED_COPY_SUFFIX = "-unsaved";

    /// <summary>What every appended block ends with, so the next jot starts on its own line.</summary>
    private const string NEW_LINE = "\n";

    public async Task<Note> CreateAsync(
        string? title = null,
        string languageId = AppConstants.DEFAULT_LANGUAGE_ID,
        CancellationToken cancellationToken = default)
    {
        var now = UtcNow();

        Note note = new()
        {
            Title = NormaliseTitle(title),
            TitleIsAuto = string.IsNullOrWhiteSpace(title),
            Content = string.Empty,
            LanguageId = languages.IsKnown(languageId) ? languageId : AppConstants.DEFAULT_LANGUAGE_ID,
            IsOpen = true,
            TabOrder = await noteRepository.GetNextTabOrderAsync(cancellationToken),
            CreatedUtc = now,
            UpdatedUtc = now
        };

        await noteRepository.InsertAsync(note, cancellationToken);

        return note;
    }

    public async Task<Note> CreateFromFileAsync(string path, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        FileInfo info = new(fullPath);

        if (!info.Exists)
        {
            throw new FileNotFoundException($"There is no file at {fullPath}.", fullPath);
        }

        var (content, encoding) = await ReadForNoteAsync(fullPath, info.Length, cancellationToken);
        var now = UtcNow();

        Note note = new()
        {
            Title = NormaliseTitle(Path.GetFileName(fullPath)),
            Content = content,
            LanguageId = languages.ResolveByPath(fullPath),
            LinkedFilePath = fullPath,
            EncodingName = encoding.WebName,
            IsOpen = true,
            TabOrder = await noteRepository.GetNextTabOrderAsync(cancellationToken),
            CreatedUtc = now,
            UpdatedUtc = now
        };

        await noteRepository.InsertAsync(note, cancellationToken);
        log.Info(
            $"NoteService - opened file - NoteId={note.Id} Bytes={info.Length.ToString(CultureInfo.InvariantCulture)} "
            + $"Encoding={encoding.WebName} Streamed={info.Length > AppConstants.LARGE_TEXT_FILE_BYTES}");

        return note;
    }

    public Task<Note?> FindByLinkedPathAsync(string path, CancellationToken cancellationToken = default) =>
        noteRepository.FindByLinkedPathAsync(Path.GetFullPath(path), cancellationToken);

    public async Task<Note> ReloadFromFileAsync(Guid id, string path, CancellationToken cancellationToken = default)
    {
        var note = await RequireNoteAsync(id, cancellationToken);
        var fullPath = Path.GetFullPath(path);
        FileInfo info = new(fullPath);

        if (!info.Exists)
        {
            throw new FileNotFoundException($"There is no file at {fullPath}.", fullPath);
        }

        var (content, encoding) = await ReadForNoteAsync(fullPath, info.Length, cancellationToken);
        var now = UtcNow();

        // Unconditional: the file on disk is the authority on this path, and the caller has just
        // decided to take it. The body it replaces is kept as a version first. The file holds no
        // functions, so they are carried over to the disk text by line.
        var remapped = LineFunctionCodec.Remap(note.Content, note.LineFunctions, content);
        await noteRepository.UpdateAfterFileSaveAsync(
            id,
            NormaliseTitle(Path.GetFileName(fullPath)),
            fullPath,
            encoding.WebName,
            content,
            LineFunctionsWrite.Set(remapped),
            now,
            ForcedSnapshot(NoteVersionReason.BeforeFileReload, now),
            cancellationToken);

        note.Title = NormaliseTitle(Path.GetFileName(fullPath));
        note.Content = content;
        note.LineFunctions = remapped;
        note.LinkedFilePath = fullPath;
        note.EncodingName = encoding.WebName;
        note.UpdatedUtc = now;

        log.Info($"NoteService - reattached file - NoteId={id} Bytes={info.Length.ToString(CultureInfo.InvariantCulture)}");

        return note;
    }

    public async Task<IReadOnlyList<Note>> RestoreOpenTabsAsync(CancellationToken cancellationToken = default)
    {
        var notes = await noteRepository.ListOpenTabsAsync(cancellationToken);

        if (notes.Count >= AppConstants.MAX_OPEN_TABS)
        {
            // A note past the cap keeps is_open = 1 for ever and is never shown again, so this is
            // a state the user needs to be able to find in the log rather than a silent truncation.
            log.Warn(
                $"NoteService - open tabs truncated - Restored={notes.Count.ToString(CultureInfo.InvariantCulture)} "
                + $"Cap={AppConstants.MAX_OPEN_TABS.ToString(CultureInfo.InvariantCulture)}. "
                + "Notes past the cap stay marked open and were not restored.");
        }

        return notes;
    }

    public Task<IReadOnlyList<NoteSummary>> SearchAsync(string? term, CancellationToken cancellationToken = default) =>
        SearchPageAsync(term, 0, cancellationToken);

    public Task<IReadOnlyList<NoteSummary>> SearchPageAsync(string? term, int offset, CancellationToken cancellationToken = default) =>
        noteRepository.ListSummariesAsync(term, AppConstants.NOTE_LIST_PAGE_SIZE, offset, cancellationToken);

    public Task<int> CountNotesAsync(string? term, CancellationToken cancellationToken = default) =>
        noteRepository.CountAsync(term, cancellationToken);

    public Task<IReadOnlyList<NoteSummary>> SearchPageAsync(
        string? term, NoteListScope scope, int offset, CancellationToken cancellationToken = default) =>
        noteRepository.ListSummariesAsync(term, scope, AppConstants.NOTE_LIST_PAGE_SIZE, offset, cancellationToken);

    public Task<int> CountNotesAsync(string? term, NoteListScope scope, CancellationToken cancellationToken = default) =>
        noteRepository.CountAsync(term, scope, cancellationToken);

    public async Task<Note> CreateInFolderAsync(Guid? folderId, CancellationToken cancellationToken = default)
    {
        var note = await CreateAsync(cancellationToken: cancellationToken);
        if (folderId is not { } folder)
        {
            return note;
        }

        if (await noteRepository.SetFolderAsync(note.Id, folder, cancellationToken))
        {
            note.FolderId = folder;
        }
        else
        {
            log.Info($"NoteService - new note left unfiled, the folder is gone - NoteId={note.Id} FolderId={folder}");
        }

        return note;
    }

    public Task<SaveContentResult> SaveContentAsync(
        Guid id, string content, int caretOffset, CancellationToken cancellationToken = default) =>
        SaveContentAsync(id, content, caretOffset, expectedUpdatedUtc: default, cancellationToken);

    public Task<SaveContentResult> SaveContentAsync(
        Guid id, string content, int caretOffset, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default) =>
        SaveContentCoreAsync(id, content, LineFunctionsWrite.Keep, caretOffset, expectedUpdatedUtc, cancellationToken);

    public Task<SaveContentResult> SaveContentAsync(
        Guid id,
        string content,
        int caretOffset,
        DateTime expectedUpdatedUtc,
        string? lineFunctions,
        CancellationToken cancellationToken = default) =>
        SaveContentCoreAsync(id, content, LineFunctionsWrite.Set(lineFunctions), caretOffset, expectedUpdatedUtc, cancellationToken);

    public async Task<DateTime?> TrySaveLineFunctionsAsync(
        Guid id, string content, string? lineFunctions, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default)
    {
        var updatedUtc = NextTimestamp(expectedUpdatedUtc);
        var applied = await noteRepository.UpdateLineFunctionsAsync(id, content, lineFunctions, expectedUpdatedUtc, updatedUtc, cancellationToken);
        if (!applied)
        {
            log.Info($"NoteService - line functions not saved, the note changed first - NoteId={id}");
            return null;
        }

        return updatedUtc;
    }

    /// <summary>The autosave write; conflict files hold the text only, since functions are not text.</summary>
    private async Task<SaveContentResult> SaveContentCoreAsync(
        Guid id,
        string content,
        LineFunctionsWrite lineFunctions,
        int caretOffset,
        DateTime expectedUpdatedUtc,
        CancellationToken cancellationToken)
    {
        var updatedUtc = NextTimestamp(expectedUpdatedUtc);

        var storedTitle = await noteRepository.UpdateContentAsync(
            id,
            content,
            lineFunctions,
            Math.Max(0, caretOffset),
            NoteTitle.FromContent(content),
            expectedUpdatedUtc,
            updatedUtc,
            ThrottledSnapshot(NoteVersionReason.Autosave, updatedUtc),
            cancellationToken);

        if (storedTitle != null)
        {
            return new SaveContentResult(true, updatedUtc, null, storedTitle);
        }

        var current = await noteRepository.GetAsync(id, cancellationToken);

        if (current == null)
        {
            // The note was deleted while this buffer was pending. Nothing was overwritten and
            // nothing was lost that the user did not ask to lose, so no conflict file is written:
            // one for every note the user deletes with a keystroke in flight would be litter.
            log.Warn($"NoteService - autosave discarded, the note is gone - NoteId={id}");
            return new SaveContentResult(false, expectedUpdatedUtc, null, NoteWasDeleted: true);
        }

        // Both texts are kept. The caller goes on from its own buffer, so its next save replaces the winner's text in
        // the row; the copy written here is then the only place that text still exists.
        var stamp = DateTime.Now.ToString(CONFLICT_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);
        var conflictPath = await WriteConflictFileAsync(id, content, stamp, string.Empty, cancellationToken);
        var storedCopyPath = await WriteConflictFileAsync(id, current.Content, stamp, CONFLICT_STORED_COPY_SUFFIX, cancellationToken);

        log.Warn(
            $"NoteService - autosave lost a concurrent update - NoteId={id} "
            + $"Expected={expectedUpdatedUtc:o} Actual={current.UpdatedUtc:o} "
            + $"ConflictFile={conflictPath ?? "(not written)"} StoredCopy={storedCopyPath ?? "(not written)"}");

        // The winner's timestamp is handed back so the caller's next save is expected to succeed.
        // Conflicting for ever, and writing a file each time, would be worse than losing once.
        return new SaveContentResult(false, current.UpdatedUtc, conflictPath, current.Title);
    }

    public Task RenameAsync(Guid id, string title, CancellationToken cancellationToken = default) =>
        RenameAsync(id, title, expectedUpdatedUtc: default, cancellationToken);

    public async Task<RenameResult> RenameAsync(
        Guid id, string title, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default)
    {
        // A blank rename hands the title back to the first line, at once rather than from the next edit; anything else
        // is the user's and is never replaced.
        var (stored, isAutomatic) = string.IsNullOrWhiteSpace(title)
            ? await ResolveBlankTitleAsync(id, cancellationToken)
            : (NormaliseTitle(title), false);
        var updatedUtc = NextTimestamp(expectedUpdatedUtc);

        var outcome = await noteRepository.SetTitleAsync(
            id, stored, isAutomatic, expectedUpdatedUtc, updatedUtc, cancellationToken);

        if (outcome == TitleWriteOutcome.NoteMissing)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }

        return new RenameResult(stored, updatedUtc, outcome == TitleWriteOutcome.Written);
    }

    public async Task SetLanguageAsync(Guid id, string languageId, CancellationToken cancellationToken = default)
    {
        var resolved = languages.IsKnown(languageId) ? languageId : AppConstants.DEFAULT_LANGUAGE_ID;

        var affected = await noteRepository.SetLanguageAsync(id, resolved, UtcNow(), cancellationToken);

        if (affected == 0)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }
    }

    public async Task SetWordWrapAsync(Guid id, bool wordWrap, CancellationToken cancellationToken = default)
    {
        var affected = await noteRepository.SetWordWrapAsync(id, wordWrap, UtcNow(), cancellationToken);

        if (affected == 0)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }
    }

    public async Task SetSpellCheckAsync(Guid id, bool enabled, CancellationToken cancellationToken = default)
    {
        var affected = await noteRepository.SetSpellCheckAsync(id, enabled, UtcNow(), cancellationToken);

        if (affected == 0)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }
    }

    public async Task SetFoldsAsync(Guid id, string? folds, CancellationToken cancellationToken = default)
    {
        var affected = await noteRepository.SetFoldsAsync(id, folds, UtcNow(), cancellationToken);

        if (affected == 0)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }
    }

    public async Task SetFormattingAsync(Guid id, string? formatting, CancellationToken cancellationToken = default)
    {
        var affected = await noteRepository.SetFormattingAsync(id, formatting, UtcNow(), cancellationToken);

        if (affected == 0)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }
    }

    public async Task CloseTabAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var state = await noteRepository.GetTabStateAsync(id, cancellationToken);
        if (state == null)
        {
            return;
        }

        await noteRepository.SetOpenStateAsync(id, isOpen: false, state.Value.TabOrder, cancellationToken);
    }

    public async Task ReopenTabAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var state = await noteRepository.GetTabStateAsync(id, cancellationToken);

        if (state == null || state.Value.IsOpen)
        {
            return;
        }

        await noteRepository.SetOpenStateAsync(
            id, isOpen: true, await noteRepository.GetNextTabOrderAsync(cancellationToken), cancellationToken);
    }

    public Task PersistTabOrderAsync(IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default) =>
        noteRepository.ReorderTabsAsync(orderedIds, cancellationToken);

    public async Task SaveStreamedToFileAsync(
        Guid id, string path, Action<TextWriter> write, Encoding encoding, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);

        // The document writes itself into a same-directory temp which then atomically replaces the file, so
        // a very large note never exists as one string AND a crash mid-write can't truncate the user's file.
        // The database keeps no copy of a file-backed note's text, so that atomicity is the only safety net.
        await AtomicFile.WriteTextAsync(fullPath, encoding, write, cancellationToken);

        var now = UtcNow();
        var affected = await noteRepository.UpdateAfterFileSaveAsync(
            id,
            NormaliseTitle(Path.GetFileName(fullPath)),
            fullPath,
            encoding.WebName,
            string.Empty,
            LineFunctionsWrite.Keep,
            now,
            NoteSnapshotRequest.None,
            cancellationToken);

        if (affected == 0)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }

        log.Info($"NoteService - streamed note saved to file - NoteId={id} Path={fullPath}");
    }

    public Task SaveToFileAsync(
        Guid id, string path, string content, Encoding encoding, CancellationToken cancellationToken = default) =>
        SaveToFileCoreAsync(id, path, content, LineFunctionsWrite.Keep, encoding, cancellationToken);

    public Task SaveToFileAsync(
        Guid id, string path, string content, string? lineFunctions, Encoding encoding, CancellationToken cancellationToken = default) =>
        SaveToFileCoreAsync(id, path, content, LineFunctionsWrite.Set(lineFunctions), encoding, cancellationToken);

    private async Task SaveToFileCoreAsync(
        Guid id, string path, string content, LineFunctionsWrite lineFunctions, Encoding encoding, CancellationToken cancellationToken)
    {
        var fullPath = Path.GetFullPath(path);

        // Written through a same-directory temp then atomically swapped in, so a crash / power loss /
        // disk-full mid-write leaves the user's original file intact rather than truncated. File.Replace
        // keeps the destination's ACLs; only the rare Move fallback (file systems without Replace) lets the
        // file inherit directory-default ACLs. The database copy is also intact for small notes, but the
        // on-disk file is the user's, so it must not be left corrupt either.
        await AtomicFile.WriteAllTextAsync(fullPath, content, encoding, cancellationToken);

        var now = UtcNow();
        var affected = await noteRepository.UpdateAfterFileSaveAsync(
            id,
            NormaliseTitle(Path.GetFileName(fullPath)),
            fullPath,
            encoding.WebName,
            content,
            lineFunctions,
            now,
            ThrottledSnapshot(NoteVersionReason.BeforeFileSave, now),
            cancellationToken);

        if (affected == 0)
        {
            throw new InvalidOperationException($"There is no note with id {id}.");
        }
    }

    public async Task<AppendResult> AppendAsync(Guid id, string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("There is nothing to append.", nameof(text));
        }

        var block = TrimOneTrailingLineBreak(text) + NEW_LINE;
        var outcome = await noteRepository.AppendContentAsync(id, block, NoteTitle.FromContent(block), NextTimestamp(default), cancellationToken);

        if (outcome == null)
        {
            if (await noteRepository.ExistsAsync(id, cancellationToken))
            {
                throw new InvalidOperationException("The note is bound to a file, so text cannot be appended to it here.");
            }

            log.Warn($"NoteService - append discarded, the note is gone - NoteId={id}");
            return new AppendResult(false, default, NoteWasDeleted: true, Appended: string.Empty);
        }

        log.Info($"NoteService - appended - NoteId={id} Chars={block.Length.ToString(CultureInfo.InvariantCulture)}");

        var appended = outcome.Value.AddedSeparator ? NEW_LINE + block : block;
        return new AppendResult(true, outcome.Value.UpdatedUtc, NoteWasDeleted: false, appended);
    }

    public async Task<RewriteResult> RemoveTrailingTextAsync(
        Guid id,
        string trailing,
        DateTime? expectedUpdatedUtc,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(trailing))
        {
            throw new ArgumentException("There is no text to remove.", nameof(trailing));
        }

        var note = await noteRepository.GetAsync(id, cancellationToken);
        if (note == null)
        {
            return new RewriteResult(RewriteOutcome.NoteMissing, default);
        }

        if (note.LinkedFilePath != null)
        {
            return new RewriteResult(RewriteOutcome.LinkedFile, default);
        }

        if (!note.Content.EndsWith(trailing, StringComparison.Ordinal))
        {
            log.Info($"NoteService - trailing text not removed, the end of the note changed - NoteId={id}");
            return new RewriteResult(RewriteOutcome.Stale, default);
        }

        if (expectedUpdatedUtc is { } expected && note.UpdatedUtc != expected)
        {
            log.Info($"NoteService - trailing text not removed, the note was written since the append - NoteId={id}");
            return new RewriteResult(RewriteOutcome.Stale, default);
        }

        var content = note.Content[..^trailing.Length];
        return await TryRewriteAsync(
            id,
            content,
            LineFunctionCodec.Remap(note.Content, note.LineFunctions, content),
            note.UpdatedUtc,
            NoteVersionReason.BeforeJotUndo,
            cancellationToken);
    }

    public async Task<Note?> FindByTitleAsync(string title, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var matches = await noteRepository.FindByTitleAsync(title.Trim(), 1, cancellationToken);
        return matches.Count == 0 ? null : await noteRepository.GetAsync(matches[0].Id, cancellationToken);
    }

    public Task<IReadOnlyList<NoteSummary>> ListTemplatesAsync(CancellationToken cancellationToken = default) =>
        noteRepository.ListByTitlePrefixAsync(AppConstants.TEMPLATE_TITLE_PREFIX, AppConstants.MAX_TEMPLATES, cancellationToken);

    public Task<Note> CreateWithContentAsync(string? title, string content, bool openTab, CancellationToken cancellationToken = default) =>
        CreateWithContentAsync(title, content, lineFunctions: null, openTab, cancellationToken);

    public async Task<Note> CreateWithContentAsync(
        string? title, string content, string? lineFunctions, bool openTab, CancellationToken cancellationToken = default)
    {
        var now = UtcNow();
        var pinned = !string.IsNullOrWhiteSpace(title);

        Note note = new()
        {
            Title = pinned ? NormaliseTitle(title) : NoteTitle.FromContent(content),
            TitleIsAuto = !pinned,
            Content = content,
            LineFunctions = lineFunctions,
            IsOpen = openTab,
            TabOrder = openTab ? await noteRepository.GetNextTabOrderAsync(cancellationToken) : 0,
            CreatedUtc = now,
            UpdatedUtc = now
        };

        await noteRepository.InsertAsync(note, cancellationToken);
        log.Info($"NoteService - created with content - NoteId={note.Id} Chars={content.Length.ToString(CultureInfo.InvariantCulture)} Pinned={pinned}");
        return note;
    }

    public Task<IReadOnlyList<NoteVersionSummary>> ListVersionsAsync(Guid id, CancellationToken cancellationToken = default) =>
        noteVersions.ListAsync(id, AppConstants.MAX_VERSIONS_LISTED, cancellationToken);

    public Task<NoteVersion?> GetVersionAsync(Guid versionId, CancellationToken cancellationToken = default) =>
        noteVersions.GetAsync(versionId, cancellationToken);

    public Task<RewriteResult> TryRewriteAsync(
        Guid id, string content, DateTime expectedUpdatedUtc, NoteVersionReason reason, CancellationToken cancellationToken = default) =>
        RewriteCoreAsync(id, content, LineFunctionsWrite.Keep, expectedUpdatedUtc, reason, cancellationToken);

    public Task<RewriteResult> TryRewriteAsync(
        Guid id,
        string content,
        string? lineFunctions,
        DateTime expectedUpdatedUtc,
        NoteVersionReason reason,
        CancellationToken cancellationToken = default) =>
        RewriteCoreAsync(id, content, LineFunctionsWrite.Set(lineFunctions), expectedUpdatedUtc, reason, cancellationToken);

    private async Task<RewriteResult> RewriteCoreAsync(
        Guid id,
        string content,
        LineFunctionsWrite lineFunctions,
        DateTime expectedUpdatedUtc,
        NoteVersionReason reason,
        CancellationToken cancellationToken)
    {
        if (expectedUpdatedUtc == default)
        {
            throw new ArgumentException("A rewrite must state the timestamp it read.", nameof(expectedUpdatedUtc));
        }

        // Race-free with the conditional write below: any change after the caller's read moves updated_utc, so a
        // note that became linked or oversize since then is Stale, not rewritten.
        var guard = await noteRepository.GetRewriteGuardAsync(id, cancellationToken);
        if (guard == null)
        {
            log.Info($"NoteService - rewrite not applied - NoteId={id} Reason={reason} Outcome={RewriteOutcome.NoteMissing}");
            return new RewriteResult(RewriteOutcome.NoteMissing, default);
        }

        var refusal = guard.Value.IsLinkedToFile ? RewriteOutcome.LinkedFile
            : guard.Value.ContentLength > AppConstants.MAX_NOTE_VERSION_CHARS ? RewriteOutcome.TooLargeToKeep
            : (RewriteOutcome?)null;
        if (refusal != null)
        {
            log.Info($"NoteService - rewrite refused - NoteId={id} Reason={reason} Outcome={refusal.Value} Chars={guard.Value.ContentLength.ToString(CultureInfo.InvariantCulture)}");
            return new RewriteResult(refusal.Value, default);
        }

        var updatedUtc = NextTimestamp(expectedUpdatedUtc);
        var storedTitle = await noteRepository.UpdateContentAsync(
            id,
            content,
            lineFunctions,
            caretOffset: null,
            NoteTitle.FromContent(content),
            expectedUpdatedUtc,
            updatedUtc,
            ForcedSnapshot(reason, updatedUtc),
            cancellationToken);

        if (storedTitle == null)
        {
            // Deliberately no conflict file: the caller rewrote from a read, so nothing typed is lost; it re-reads and decides.
            var outcome = await noteRepository.ExistsAsync(id, cancellationToken) ? RewriteOutcome.Stale : RewriteOutcome.NoteMissing;
            log.Info($"NoteService - rewrite not applied - NoteId={id} Reason={reason} Outcome={outcome}");
            return new RewriteResult(outcome, default);
        }
        return new RewriteResult(RewriteOutcome.Applied, updatedUtc);
    }

    public async Task<RewriteResult> RestoreVersionAsync(
        Guid id, Guid versionId, DateTime expectedUpdatedUtc, CancellationToken cancellationToken = default)
    {
        var version = await noteVersions.GetAsync(versionId, cancellationToken);
        if (version == null || version.NoteId != id)
        {
            throw new InvalidOperationException($"There is no version {versionId} of note {id}.");
        }

        // Restoring the text and functions the note already holds would only store a redundant BeforeRestore version.
        var current = await noteRepository.GetAsync(id, cancellationToken);
        if (current != null
            && current.UpdatedUtc == expectedUpdatedUtc
            && string.Equals(current.Content, version.Content, StringComparison.Ordinal)
            && LineFunctionCodec.Equivalent(current.Content, current.LineFunctions, version.LineFunctions))
        {
            log.Info($"NoteService - restore skipped; the note already holds that text - NoteId={id} VersionId={versionId}");
            return new RewriteResult(RewriteOutcome.NothingToChange, current.UpdatedUtc);
        }

        var result = await TryRewriteAsync(
            id, version.Content, version.LineFunctions, expectedUpdatedUtc, NoteVersionReason.BeforeRestore, cancellationToken);
        log.Info($"NoteService - restored version - NoteId={id} VersionId={versionId} Outcome={result.Outcome}");
        return result;
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        // Step 1: capture what the files are called, before anything is removed. After the
        // cascade there is no pointer left to them.
        var attachments = await attachmentRepository.ListForNoteAsync(id, cancellationToken);

        // Step 2: the commit point is the note's own delete: one statement, in a transaction; ON DELETE
        // CASCADE takes the attachment and quick-note rows with it. From there on the database is
        // consistent whatever happens next. The quick notes are also removed just before it, in their own
        // statement, so a database opened with foreign keys off (a hand-edited copy, an old tool) leaves
        // nothing behind; if that statement fails, nothing has been deleted yet.
        await quickNoteRepository.DeleteForNoteAsync(id, cancellationToken);
        await noteRepository.DeleteAsync(id, cancellationToken);

        // Step 3: the files. Each deletion is individually guarded, because one locked file must
        // not abort the loop or fail an operation the database already committed.
        var removedFiles = 0;

        foreach (var attachment in attachments)
        {
            if (TryDeleteAttachmentFile(attachment.FileName))
            {
                removedFiles++;
            }

            TryDeleteThumbnail(attachment.Id);
            TryDeleteOriginals(attachment.Id);
        }

        log.Info(
            $"NoteService - deleted note - NoteId={id} Attachments={attachments.Count.ToString(CultureInfo.InvariantCulture)} "
            + $"FilesRemoved={removedFiles.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// What a blank rename stores: a note bound to a file keeps the file's name, as every other route does; any other
    /// note follows its first line again. The placeholder when the note is gone, which the write then reports.
    /// </summary>
    private async Task<(string Title, bool IsAutomatic)> ResolveBlankTitleAsync(Guid id, CancellationToken cancellationToken)
    {
        var source = await noteRepository.GetTitleSourceAsync(id, NoteTitle.SCAN_LIMIT_CHARS, cancellationToken);
        if (source == null)
        {
            return (AppConstants.UNTITLED_NOTE_TITLE, true);
        }

        return source.Value.LinkedFilePath is { } linkedFilePath
            ? (NormaliseTitle(Path.GetFileName(linkedFilePath)), false)
            : (NoteTitle.FromContent(source.Value.ContentStart), true);
    }

    /// <summary>Now, but never at or before what the row already carries, so a write cannot move <c>updated_utc</c> backwards.</summary>
    private DateTime NextTimestamp(DateTime expectedUpdatedUtc)
    {
        var now = UtcNow();
        return expectedUpdatedUtc != default && now <= expectedUpdatedUtc ? expectedUpdatedUtc.AddTicks(1) : now;
    }

    private DateTime UtcNow() => time.GetUtcNow().UtcDateTime;

    /// <summary>Trims, substitutes the placeholder for blank, and caps the length.</summary>
    /// <remarks>
    /// The cap used to live only in the rename dialog's <c>MaxLength</c>, so every other route to
    /// a title — opening a file with a very long name, or any future caller — had no bound at all.
    /// </remarks>
    private static string NormaliseTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return AppConstants.UNTITLED_NOTE_TITLE;
        }

        var trimmed = title.Trim();

        return trimmed.Length <= AppConstants.MAX_TITLE_LENGTH
            ? trimmed
            : trimmed.Substring(0, AppConstants.MAX_TITLE_LENGTH);
    }

    /// <summary>
    /// Reads a text file, honouring a byte-order mark and falling back to UTF-8.
    /// </summary>
    /// <remarks>
    /// UTF-8 without a BOM is the right default in 2026 and is what every editor assumes. A file
    /// in a legacy single-byte codepage will decode with replacement characters rather than
    /// failing, which is the behaviour a notepad wants: the user can see the file, and saving it
    /// back is their decision.
    /// </remarks>
    /// <summary>
    /// The text to store for a note bound to a file. A small file is read whole and kept in the
    /// database, as always. A large one is not read here at all: its content stays empty in the
    /// database and the editor streams it from disk; only the encoding is sniffed.
    /// </summary>
    private static async Task<(string Content, Encoding Encoding)> ReadForNoteAsync(
        string path, long length, CancellationToken cancellationToken)
    {
        if (length <= AppConstants.LARGE_TEXT_FILE_BYTES)
        {
            return await ReadTextWithEncodingAsync(path, cancellationToken);
        }

        return (string.Empty, await DetectEncodingAsync(path, cancellationToken));
    }

    private static async Task<Encoding> DetectEncodingAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, AppConstants.FILE_STREAM_BUFFER_BYTES, FileOptions.Asynchronous);
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        // The mark is only examined once something has been read.
        var probe = new char[AppConstants.FILE_STREAM_BUFFER_BYTES];
        await reader.ReadAsync(probe.AsMemory(), cancellationToken);
        return reader.CurrentEncoding;
    }

    private static async Task<(string Content, Encoding Encoding)> ReadTextWithEncodingAsync(
        string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            AppConstants.FILE_STREAM_BUFFER_BYTES,
            FileOptions.Asynchronous);

        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

        var content = await reader.ReadToEndAsync(cancellationToken);

        // CurrentEncoding is only correct once something has been read, which is why it is taken
        // after ReadToEndAsync rather than before.
        return (content, reader.CurrentEncoding);
    }

    /// <summary>Keeps the pre-image unless a version of this note was kept within the last interval.</summary>
    private static NoteSnapshotRequest ThrottledSnapshot(NoteVersionReason reason, DateTime nowUtc) => new(
        Guid.NewGuid(),
        reason,
        Force: false,
        nowUtc,
        nowUtc.AddMinutes(-AppConstants.NOTE_VERSION_INTERVAL_MINUTES),
        AppConstants.MAX_NOTE_VERSION_CHARS,
        AppConstants.MAX_NOTE_VERSIONS_PER_NOTE);

    /// <summary>Keeps the pre-image regardless of the interval: the write replaces text the user did not just type.</summary>
    private static NoteSnapshotRequest ForcedSnapshot(NoteVersionReason reason, DateTime nowUtc) =>
        ThrottledSnapshot(reason, nowUtc) with { Force = true };

    private static string TrimOneTrailingLineBreak(string text)
    {
        if (text.EndsWith("\r\n", StringComparison.Ordinal))
        {
            return text[..^2];
        }

        return text.EndsWith('\n') || text.EndsWith('\r') ? text[..^1] : text;
    }

    private async Task<Note> RequireNoteAsync(Guid id, CancellationToken cancellationToken)
    {
        return await noteRepository.GetAsync(id, cancellationToken)
            ?? throw new InvalidOperationException($"There is no note with id {id}.");
    }

    public Task<string?> SaveUnsavedCopyAsync(Guid id, string content, CancellationToken cancellationToken = default)
    {
        var stamp = DateTime.Now.ToString(CONFLICT_TIMESTAMP_FORMAT, CultureInfo.InvariantCulture);
        return WriteConflictFileAsync(id, content, stamp, UNSAVED_COPY_SUFFIX, cancellationToken);
    }

    /// <summary>
    /// Writes a losing autosave buffer to <c>conflicts/</c> and returns the path, or null when
    /// even that failed.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The alternative considered and rejected was a modal "keep yours or theirs?" prompt. It
    /// would arrive 500 ms after the user stopped typing, in a window they may not be looking at,
    /// about a note they may have moved on from — and the correct answer is almost always "keep
    /// both", which a file gives them without asking anything.
    /// </para>
    /// <para>
    /// A failure here is reported and swallowed on purpose: it is already the recovery path, and
    /// throwing would replace "your text is in this file" with a generic error and no file.
    /// </para>
    /// </remarks>
    private async Task<string?> WriteConflictFileAsync(
        Guid id, string content, string stamp, string suffix, CancellationToken cancellationToken)
    {
        var fileName = $"{id:N}-{stamp}{suffix}{CONFLICT_FILE_EXTENSION}";
        var path = Path.Combine(paths.ConflictsDirectory, fileName);

        try
        {
            Directory.CreateDirectory(paths.ConflictsDirectory);
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken);

            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Error($"NoteService - the conflicting buffer could not be written - NoteId={id} Path={path}", ex);
            return null;
        }
    }

    private bool TryDeleteAttachmentFile(string fileName)
    {
        try
        {
            fileStore.Delete(fileName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // The row is already gone, so this file is now an orphan and the startup sweep will
            // quarantine it. Failing the delete here would tell the user the note was not deleted
            // when in fact it was.
            log.Warn($"NoteService - attachment file left behind - FileName={fileName} Error={ex.GetType().Name}");
            return false;
        }
    }

    private void TryDeleteOriginals(Guid attachmentId)
    {
        try
        {
            fileStore.DeleteOriginals(attachmentId);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"NoteService - original left behind - AttachmentId={attachmentId} Error={ex.GetType().Name}");
        }
    }

    private void TryDeleteThumbnail(Guid attachmentId)
    {
        try
        {
            File.Delete(paths.GetThumbnailPath(attachmentId));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A thumbnail is a regenerable cache entry. Leaving one behind costs a few kilobytes
            // and nothing else.
            log.Warn($"NoteService - thumbnail left behind - AttachmentId={attachmentId} Error={ex.GetType().Name}");
        }
    }
}
