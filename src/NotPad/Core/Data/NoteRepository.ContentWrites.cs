using Microsoft.EntityFrameworkCore;
using NotPad.Core.Data.Ef;

namespace NotPad.Core.Data;

internal sealed partial class NoteRepository
{
    /// <remarks>
    /// <para>
    /// <b>The <c>updated_utc</c> precondition is the whole point.</b> Launching the application twice is permitted,
    /// and both copies restore the same <c>is_open = 1</c> tabs, so two processes end up with a
    /// live 500 ms autosave timer over the same row. Without the precondition, whichever wrote
    /// second replaced the other's paragraph wholesale, both writes succeeded, and nothing
    /// anywhere detected it. With it, the loser affects zero rows and the caller can keep the
    /// text rather than discard it.
    /// </para>
    /// <para>
    /// The title rides in the same statement while the row is automatic and unlinked, so a failed
    /// save retries it with the body and a rename is never overwritten.
    /// </para>
    /// <para>
    /// A null caret keeps the stored caret, clamped to the new length: a whole-body rewrite made
    /// away from the editor (restore, link rename, sync import) has no caret of its own to write.
    /// </para>
    /// <para>
    /// Line functions ride in the same statement, so they share the precondition; <see cref="LineFunctionsWrite.Keep"/>
    /// leaves them as stored.
    /// </para>
    /// </remarks>
    public Task<string?> UpdateContentAsync(
        Guid id,
        string content,
        LineFunctionsWrite lineFunctions,
        int? caretOffset,
        string derivedTitle,
        DateTime expectedUpdatedUtc,
        DateTime updatedUtc,
        NoteSnapshotRequest snapshot,
        CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<string?>(
            async (context, token) =>
            {
                // Snapshot first, so it sees the pre-image; one transaction, so a stale expectation rolls the
                // version back with the write and a lost race leaves no version behind. The transaction also makes
                // the title read back below the one this write left.
                await using var transaction = await context.Database.BeginTransactionAsync(token);
                var snapshotted = await TrySnapshotAsync(context, id, content, lineFunctions, snapshot, token);

                // A caller that cannot state what it expects — the first write after a load that
                // did not record it — gets the unconditional statement rather than a precondition
                // built from a guess, which would fail every time and write nothing.
                var row = context.Notes.Where(n => n.Id == id);
                if (expectedUpdatedUtc != default)
                {
                    row = row.Where(n => n.UpdatedUtc == expectedUpdatedUtc);
                }

                var contentLength = caretOffset == null ? SqliteLength(content) : 0;
                var written = await row.ExecuteUpdateAsync(
                    setters =>
                    {
                        setters
                            .SetProperty(n => n.Content, content)
                            .SetProperty(n => n.Title, n => n.TitleIsAuto && n.LinkedFilePath == null ? derivedTitle : n.Title)
                            .SetProperty(n => n.UpdatedUtc, updatedUtc);

                        if (caretOffset is { } caret)
                        {
                            setters.SetProperty(n => n.CaretOffset, caret);
                        }
                        else
                        {
                            setters.SetProperty(n => n.CaretOffset, n => Math.Min(n.CaretOffset, contentLength));
                        }

                        if (lineFunctions.IsWrite)
                        {
                            setters.SetProperty(n => n.LineFunctions, lineFunctions.Encoded);
                        }
                    },
                    token);

                // Zero rows is a stale expectation or a missing row: nothing was written, so no version is kept either.
                if (written == 0)
                {
                    await transaction.RollbackAsync(token);
                    return null;
                }

                var storedTitle = await context.Notes.Where(n => n.Id == id).Select(n => n.Title).FirstAsync(token);

                if (snapshotted)
                {
                    await PruneVersionsAsync(context, id, snapshot, token);
                }

                await transaction.CommitAsync(token);
                return storedTitle;
            },
            cancellationToken);

    /// <remarks>
    /// Every <c>SET</c> expression reads the row as it was before the update, which is SQLite's semantics, so the title
    /// test sees the old body. A file-linked note is refused: its text belongs to the file, not to this database.
    /// </remarks>
    public Task<AppendOutcome?> AppendContentAsync(
        Guid id, string text, string derivedTitleIfEmpty, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<AppendOutcome?>(
            async (context, token) =>
            {
                // The probe and the write are one transaction, so the separator it reports is the one this write added.
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                var row = context.Notes.Where(n => n.Id == id && n.LinkedFilePath == null);
                var probe = await row
                    .Select(n => new { AddsSeparator = n.Content != string.Empty && !n.Content.EndsWith(LINE_FEED) })
                    .FirstOrDefaultAsync(token);
                if (probe == null)
                {
                    return null;
                }

                var appended = probe.AddsSeparator ? LINE_FEED + text : text;
                var written = await row.ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(n => n.Content, n => n.Content + appended)
                        .SetProperty(
                            n => n.Title,
                            n => n.TitleIsAuto && n.LinkedFilePath == null && n.Content.Trim() == string.Empty ? derivedTitleIfEmpty : n.Title)
                        .SetProperty(n => n.UpdatedUtc, updatedUtc),
                    token);

                AppendOutcome? outcome = null;
                if (written > 0)
                {
                    var stored = await context.Notes.Where(n => n.Id == id).Select(n => new { n.UpdatedUtc, n.Title }).FirstAsync(token);
                    outcome = new AppendOutcome(stored.UpdatedUtc, stored.Title, AddedSeparator: probe.AddsSeparator);
                }

                await transaction.CommitAsync(token);
                return outcome;
            },
            cancellationToken);

    /// <remarks>
    /// Writes the body without touching <c>caret_offset</c>, and the line functions as the caller says (kept on Save to
    /// File, remapped on a reload from disk). Saving to a file used to write back the caret offset it had read from the
    /// row moments earlier, which threw away the position the tab was actually at. Leaving the column alone is both
    /// simpler and correct: the most recent autosave already wrote the live caret, and Ctrl+S does not move it.
    /// </remarks>
    public Task<int> UpdateAfterFileSaveAsync(
        Guid id,
        string title,
        string linkedFilePath,
        string encodingName,
        string content,
        LineFunctionsWrite lineFunctions,
        DateTime updatedUtc,
        NoteSnapshotRequest snapshot,
        CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                // One transaction, because the binding and the body together are one fact: this note is
                // now bound to this file and holds this text. Run separately, a second statement
                // that failed left the row claiming to be freshly saved to a file while its
                // content was stale — the one place updated_utc could outrun what it describes.
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                var snapshotted = await TrySnapshotAsync(context, id, content, lineFunctions, snapshot, token);

                var affected = await context.Notes
                    .Where(n => n.Id == id)
                    .ExecuteUpdateAsync(
                        setters =>
                        {
                            setters
                                .SetProperty(n => n.Title, title)
                                .SetProperty(n => n.TitleIsAuto, false)
                                .SetProperty(n => n.LinkedFilePath, linkedFilePath)
                                .SetProperty(n => n.EncodingName, encodingName)
                                .SetProperty(n => n.Content, content)
                                .SetProperty(n => n.UpdatedUtc, updatedUtc);

                            if (lineFunctions.IsWrite)
                            {
                                setters.SetProperty(n => n.LineFunctions, lineFunctions.Encoded);
                            }
                        },
                        token);

                if (snapshotted)
                {
                    await PruneVersionsAsync(context, id, snapshot, token);
                }

                await transaction.CommitAsync(token);

                return affected;
            },
            cancellationToken);

    /// <remarks>
    /// Zero rows means another writer got there first; nothing else is touched, so the caller reloads instead of writing
    /// conflict files.
    /// </remarks>
    public Task<bool> UpdateLineFunctionsAsync(
        Guid id,
        string expectedContent,
        string? lineFunctions,
        DateTime expectedUpdatedUtc,
        DateTime updatedUtc,
        CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) => await context.Notes
                .Where(n => n.Id == id && n.UpdatedUtc == expectedUpdatedUtc && n.Content == expectedContent)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(n => n.LineFunctions, lineFunctions)
                        .SetProperty(n => n.UpdatedUtc, updatedUtc),
                    token) > 0,
            cancellationToken);

    /// <summary>
    /// Copies the row's current body into <c>note_versions</c> when <paramref name="snapshot"/> asks for it and its
    /// throttle allows. True when a version row was inserted. Runs inside the caller's transaction.
    /// </summary>
    /// <remarks>
    /// Skipped for an empty body, an unchanged body, an oversize body, and a body equal to the newest version already
    /// kept (text and line functions). A change to line functions alone makes no version, except under a forced snapshot
    /// that writes functions (a restore): there the functions being replaced are kept too, since the restore may change
    /// nothing else. The pre-image is read only once all of that holds, so it is never longer than
    /// <see cref="NoteSnapshotRequest.MaxChars"/>.
    /// </remarks>
    /// <param name="lineFunctions">
    /// What the write stores for functions. A forced snapshot that sets them also keeps a pre-image whose text is
    /// unchanged but whose functions differ; autosave (never forced) still keeps no version for functions alone.
    /// </param>
    private static async Task<bool> TrySnapshotAsync(
        NotPadDbContext context,
        Guid id,
        string content,
        LineFunctionsWrite lineFunctions,
        NoteSnapshotRequest snapshot,
        CancellationToken cancellationToken)
    {
        if (!snapshot.IsRequested)
        {
            return false;
        }

        var nowUtc = snapshot.NowUtc;
        if (!snapshot.Force)
        {
            // Whether a version was kept within the throttle interval. A version stamped after now (a clock that ran
            // ahead and was corrected) is not "recent": counting it would stop autosave versions until the clock caught up.
            var throttleCutoffUtc = snapshot.ThrottleCutoffUtc;
            if (await context.NoteVersions.AnyAsync(
                    v => v.NoteId == id && v.CreatedUtc > throttleCutoffUtc && v.CreatedUtc <= nowUtc,
                    cancellationToken))
            {
                return false;
            }
        }

        var maxChars = snapshot.MaxChars;
        var newestVersion = context.NoteVersions
            .Where(v => v.NoteId == id)
            .OrderByDescending(v => v.CreatedUtc)
            .ThenByDescending(v => v.Id)
            .Take(1);
        var keepable = context.Notes.Where(n =>
            n.Id == id
            && n.Content != string.Empty
            && n.Content.Length <= maxChars
            && !newestVersion.Any(v => v.Content == n.Content && v.LineFunctions == n.LineFunctions));

        var storedFunctions = lineFunctions.Encoded;
        var changed = snapshot.Force && lineFunctions.IsWrite
            ? keepable.Where(n => n.Content != content || n.LineFunctions != storedFunctions)
            : keepable.Where(n => n.Content != content);

        var preImage = await changed
            .Select(n => new { n.Title, n.Content, CharCount = n.Content.Length, n.LineFunctions })
            .FirstOrDefaultAsync(cancellationToken);
        if (preImage == null)
        {
            return false;
        }

        context.NoteVersions.Add(new NoteVersionEntity
        {
            Id = snapshot.VersionId,
            NoteId = id,
            Title = preImage.Title,
            CharCount = preImage.CharCount,
            Reason = (int)snapshot.Reason,
            CreatedUtc = nowUtc,
            Content = preImage.Content,
            LineFunctions = preImage.LineFunctions
        });
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Keeps the newest <see cref="NoteSnapshotRequest.KeepPerNote"/> versions of the note: the one this write just kept,
    /// then the rest newest first.
    /// </summary>
    /// <remarks>
    /// The version just kept ranks first whatever its stamp: after a backward clock step it carries the earliest stamp,
    /// and ordering by time alone would delete it in the same write.
    /// </remarks>
    private static Task PruneVersionsAsync(NotPadDbContext context, Guid id, NoteSnapshotRequest snapshot, CancellationToken cancellationToken)
    {
        var keptVersionId = snapshot.VersionId;
        var keep = snapshot.KeepPerNote;

        return context.NoteVersions
            .Where(v => v.NoteId == id
                && !context.NoteVersions
                    .Where(w => w.NoteId == id)
                    .OrderByDescending(w => w.Id == keptVersionId)
                    .ThenByDescending(w => w.CreatedUtc)
                    .ThenByDescending(w => w.Id)
                    .Take(keep)
                    .Select(w => w.Id)
                    .Contains(v.Id))
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>
    /// What SQLite's <c>length()</c> gives <paramref name="text"/> once stored: its characters before the first NUL, a
    /// surrogate pair counting once. A null caret is clamped to it, as the statement this replaced clamped it to
    /// <c>length(@content)</c>.
    /// </summary>
    private static int SqliteLength(string text)
    {
        var end = text.IndexOf(NUL);
        var stored = text.AsSpan(0, end < 0 ? text.Length : end);

        var length = 0;
        var index = 0;
        while (index < stored.Length)
        {
            index += index + 1 < stored.Length && char.IsSurrogatePair(stored[index], stored[index + 1]) ? 2 : 1;
            length++;
        }

        return length;
    }
}
