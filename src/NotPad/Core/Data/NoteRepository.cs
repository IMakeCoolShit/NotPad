using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>LINQ over the <c>notes</c> table through Entity Framework. No SQL text anywhere.</summary>
/// <remarks>
/// <para>
/// Every value reaches the database as a bound parameter. Search is the only place a user string reaches a query, and it
/// is bound as a <c>LIKE</c> pattern with <c>%</c>, <c>_</c> and <c>\</c> escaped in C# first, so a search for
/// <c>100%</c> matches the literal text rather than everything.
/// </para>
/// <para>
/// <b>Every method runs through <see cref="NotPadDbContextFactory.ExecuteAsync{T}"/> (the two search reads through
/// <see cref="NotPadDbContextFactory.ExecuteReadInterruptibleAsync{T}"/>), which puts it on a thread-pool thread.</b> The
/// provider's async members are synchronous underneath, so without that the entire data layer executed on whichever
/// thread called it — in practice the UI thread, on every autosave, every tab switch and every keystroke in the search box.
/// </para>
/// <para>
/// <b>Nothing here reads a row in order to write it back.</b> The metadata setters each write one column and
/// <c>updated_utc</c> in one <c>ExecuteUpdate</c>. The read-modify-write they replaced loaded the note's entire body to
/// change a boolean — a measured 120 ms freeze to toggle word wrap on a large note — and wrote back <c>is_open</c> and
/// <c>tab_order</c> as they had been at the read, silently reverting a tab another writer had closed in between.
/// </para>
/// </remarks>
internal sealed class NoteRepository(NotPadDbContextFactory connectionFactory) : INoteRepository
{
    /// <summary>The escape character of every <c>LIKE</c> here: the one <see cref="LikePattern.Escape"/> escapes with.</summary>
    private const string LIKE_ESCAPE = "\\";

    /// <summary>The <c>LIKE</c> wildcard for any run of characters.</summary>
    private const string LIKE_ANY = "%";

    /// <summary>The line break an append puts after a body that does not already end with one.</summary>
    private const string LINE_FEED = "\n";

    /// <summary>Where SQLite's <c>length()</c> stops counting a string.</summary>
    private const char NUL = '\0';

    /// <summary>A search hit in the title. Ranks first and carries no snippet.</summary>
    private const int TITLE_MATCH = 1;

    /// <summary>A search hit in the body only. Ranks after every title hit and carries a snippet.</summary>
    private const int BODY_MATCH = 2;

    /// <summary>No search hit. Ranks after every hit, so a page cut over all notes holds the hits first.</summary>
    private const int NO_MATCH = 3;

    public Task<Note?> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<Note?>(
            async (context, token) => await context.Notes.FirstOrDefaultAsync(n => n.Id == id, token) is { } row ? MapNote(row) : null,
            cancellationToken);

    public Task<bool> ExistsAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Notes.AnyAsync(n => n.Id == id, token),
            cancellationToken);

    public Task<Note?> FindByLinkedPathAsync(string linkedFilePath, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<Note?>(
            async (context, token) => await context.Notes
                .Where(n => n.LinkedFilePath == linkedFilePath)
                .OrderByDescending(n => n.UpdatedUtc)
                .FirstOrDefaultAsync(token) is { } row
                ? MapNote(row)
                : null,
            cancellationToken);

    public Task<IReadOnlyList<NoteSummary>> ListSummariesAsync(
        string? searchTerm, int limit, int offset, CancellationToken cancellationToken = default) =>
        ListSummariesAsync(searchTerm, NoteListScope.All, limit, offset, cancellationToken);

    public Task<IReadOnlyList<NoteSummary>> ListSummariesAsync(
        string? searchTerm, NoteListScope scope, int limit, int offset, CancellationToken cancellationToken = default)
    {
        var folderId = ScopeFolderId(scope);
        var search = ParseSearchTerm(searchTerm);
        var boundedLimit = ClampLimit(limit);
        var boundedOffset = Math.Max(0, offset);

        return connectionFactory.ExecuteReadInterruptibleAsync<IReadOnlyList<NoteSummary>>(
            async (context, token) =>
            {
                var notes = InScope(context, scope.Kind, folderId);
                if (search is { } term)
                {
                    return await SearchSummariesAsync(context, notes, term, boundedLimit, boundedOffset, token);
                }

                // The unfiltered list: walks ix_notes_updated (one folder's walks ix_notes_folder) and never touches a body.
                return await notes
                    .OrderByDescending(n => n.UpdatedUtc)
                    .Select(ToSummary(context))
                    .Skip(boundedOffset)
                    .Take(boundedLimit)
                    .ToListAsync(token);
            },
            cancellationToken);
    }

    public Task<int> CountAsync(string? searchTerm, CancellationToken cancellationToken = default) =>
        CountAsync(searchTerm, NoteListScope.All, cancellationToken);

    public Task<int> CountAsync(string? searchTerm, NoteListScope scope, CancellationToken cancellationToken = default)
    {
        var folderId = ScopeFolderId(scope);
        var search = ParseSearchTerm(searchTerm);

        return connectionFactory.ExecuteReadInterruptibleAsync(
            (context, token) =>
            {
                var notes = InScope(context, scope.Kind, folderId);
                if (search is { } term)
                {
                    var pattern = term.Pattern;
                    notes = notes.Where(n => EF.Functions.Like(n.Title, pattern, LIKE_ESCAPE) || EF.Functions.Like(n.Content, pattern, LIKE_ESCAPE));
                }

                return notes.CountAsync(token);
            },
            cancellationToken);
    }

    /// <remarks>Exact title lookup, case-insensitive, newest first; walks <c>ix_notes_title_nocase</c>.</remarks>
    public Task<IReadOnlyList<NoteSummary>> FindByTitleAsync(string title, int limit, CancellationToken cancellationToken = default)
    {
        var boundedLimit = ClampTitleLimit(limit);

        return connectionFactory.ExecuteAsync<IReadOnlyList<NoteSummary>>(
            async (context, token) => await context.Notes
                .Where(n => EF.Functions.Collate(n.Title, NotPadDbContext.NOCASE) == title)
                .OrderByDescending(n => n.UpdatedUtc)
                .ThenBy(n => n.Id)
                .Select(ToSummary(context))
                .Take(boundedLimit)
                .ToListAsync(token),
            cancellationToken);
    }

    public Task<IReadOnlyList<NoteSummary>> ListByTitlePrefixAsync(string prefix, int limit, CancellationToken cancellationToken = default)
    {
        var pattern = LikePattern.Escape(prefix) + LIKE_ANY;
        var boundedLimit = ClampLimit(limit);

        return connectionFactory.ExecuteAsync<IReadOnlyList<NoteSummary>>(
            async (context, token) => await context.Notes
                .Where(n => EF.Functions.Like(n.Title, pattern, LIKE_ESCAPE))
                .OrderBy(n => EF.Functions.Collate(n.Title, NotPadDbContext.NOCASE))
                .ThenBy(n => n.Id)
                .Select(ToSummary(context))
                .Take(boundedLimit)
                .ToListAsync(token),
            cancellationToken);
    }

    public Task<string?> GetTitleAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Notes.Where(n => n.Id == id).Select(n => n.Title).FirstOrDefaultAsync(token),
            cancellationToken);

    public Task<IReadOnlyList<Note>> ListOpenTabsAsync(CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<IReadOnlyList<Note>>(
            async (context, token) =>
            {
                // Bounded even though the caller cannot ask for more, but bounded far above the
                // side panel's page size: a note dropped from this list keeps is_open = 1 for
                // ever, is never shown again, and its tab_order then collides with every new tab.
                var rows = await OpenNotes(context)
                    .OrderBy(n => n.TabOrder)
                    .ThenBy(n => n.CreatedUtc)
                    .Take(AppConstants.MAX_OPEN_TABS)
                    .ToListAsync(token);

                return rows.ConvertAll(MapNote);
            },
            cancellationToken);

    /// <remarks>The caller's ids bound the result, and EF binds them as parameters, never a concatenated <c>IN</c> list.</remarks>
    public Task<IReadOnlyDictionary<Guid, Guid?>> ListFoldersAsync(IReadOnlyCollection<Guid> noteIds, CancellationToken cancellationToken = default)
    {
        if (noteIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyDictionary<Guid, Guid?>>(new Dictionary<Guid, Guid?>());
        }

        List<Guid> ids = [.. noteIds];
        return connectionFactory.ExecuteAsync<IReadOnlyDictionary<Guid, Guid?>>(
            async (context, token) => await context.Notes
                .Where(n => ids.Contains(n.Id))
                .Select(n => new { n.Id, n.FolderId })
                .ToDictionaryAsync(row => row.Id, row => row.FolderId, token),
            cancellationToken);
    }

    public Task<int> GetNextTabOrderAsync(CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) => (await OpenNotes(context).MaxAsync(n => (int?)n.TabOrder, token) ?? -1) + 1,
            cancellationToken);

    public Task<DateTime?> GetUpdatedUtcAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Notes.Where(n => n.Id == id).Select(n => (DateTime?)n.UpdatedUtc).FirstOrDefaultAsync(token),
            cancellationToken);

    public Task<NoteTabState?> GetTabStateAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<NoteTabState?>(
            async (context, token) => await context.Notes
                .Where(n => n.Id == id)
                .Select(n => new { n.IsOpen, n.TabOrder })
                .FirstOrDefaultAsync(token) is { } row
                ? new NoteTabState(row.IsOpen, row.TabOrder)
                : null,
            cancellationToken);

    public Task<NoteTitleSource?> GetTitleSourceAsync(Guid id, int maxChars, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<NoteTitleSource?>(
            async (context, token) => await context.Notes
                .Where(n => n.Id == id)
                .Select(n => new { ContentStart = n.Content.Substring(0, maxChars), n.LinkedFilePath })
                .FirstOrDefaultAsync(token) is { } row
                ? new NoteTitleSource(row.ContentStart, row.LinkedFilePath)
                : null,
            cancellationToken);

    public Task<NoteRewriteGuard?> GetRewriteGuardAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync<NoteRewriteGuard?>(
            async (context, token) => await context.Notes
                .Where(n => n.Id == id)
                .Select(n => new { ContentLength = n.Content.Length, IsLinkedToFile = n.LinkedFilePath != null })
                .FirstOrDefaultAsync(token) is { } row
                ? new NoteRewriteGuard(row.ContentLength, row.IsLinkedToFile)
                : null,
            cancellationToken);

    public Task InsertAsync(Note note, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                context.Notes.Add(ToEntity(note));
                await context.SaveChangesAsync(token);
            },
            cancellationToken);

    public Task<TitleWriteOutcome> SetTitleAsync(
        Guid id,
        string title,
        bool isAutomatic,
        DateTime expectedUpdatedUtc,
        DateTime updatedUtc,
        CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                // One transaction: "did the row still carry what the caller saw" and the write are one fact.
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                var row = context.Notes.Where(n => n.Id == id);
                TitleWriteOutcome outcome;
                if (expectedUpdatedUtc != default
                    && await WriteTitleAsync(row.Where(n => n.UpdatedUtc == expectedUpdatedUtc), title, isAutomatic, updatedUtc, token) > 0)
                {
                    outcome = TitleWriteOutcome.Written;
                }
                else
                {
                    var affected = await WriteTitleAsync(row, title, isAutomatic, updatedUtc, token);
                    outcome = affected == 0 ? TitleWriteOutcome.NoteMissing
                        : expectedUpdatedUtc == default ? TitleWriteOutcome.Written
                        : TitleWriteOutcome.WrittenOverNewerRow;
                }

                await transaction.CommitAsync(token);
                return outcome;
            },
            cancellationToken);

    public Task<int> SetLanguageAsync(Guid id, string languageId, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
        ExecuteMetadataAsync(id, updatedUtc, setters => setters.SetProperty(n => n.LanguageId, languageId), cancellationToken);

    public Task<int> SetWordWrapAsync(Guid id, bool wordWrap, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
        ExecuteMetadataAsync(id, updatedUtc, setters => setters.SetProperty(n => n.WordWrap, wordWrap), cancellationToken);

    public Task<int> SetSpellCheckAsync(Guid id, bool spellCheck, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
        ExecuteMetadataAsync(id, updatedUtc, setters => setters.SetProperty(n => n.SpellCheck, spellCheck), cancellationToken);

    /// <remarks>
    /// Files a note, or unfiles it with a null folder. Leaves <c>updated_utc</c> alone, so an open tab sees no
    /// conflict, and writes nothing when the folder does not exist.
    /// </remarks>
    public Task<bool> SetFolderAsync(Guid id, Guid? folderId, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                var row = context.Notes.Where(n => n.Id == id);
                if (folderId is { } folder)
                {
                    row = row.Where(n => context.NoteFolders.Any(f => f.Id == folder));
                }

                return await row.ExecuteUpdateAsync(setters => setters.SetProperty(n => n.FolderId, folderId), token) == 1;
            },
            cancellationToken);

    public Task<int> SetFoldsAsync(Guid id, string? folds, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
        ExecuteMetadataAsync(id, updatedUtc, setters => setters.SetProperty(n => n.Folds, folds), cancellationToken);

    public Task<int> SetFormattingAsync(Guid id, string? formatting, DateTime updatedUtc, CancellationToken cancellationToken = default) =>
        ExecuteMetadataAsync(id, updatedUtc, setters => setters.SetProperty(n => n.Formatting, formatting), cancellationToken);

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

    public Task SetOpenStateAsync(Guid id, bool isOpen, int tabOrder, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Notes
                .Where(n => n.Id == id)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(n => n.IsOpen, isOpen)
                        .SetProperty(n => n.TabOrder, tabOrder),
                    token),
            cancellationToken);

    public Task ReorderTabsAsync(IReadOnlyList<Guid> orderedIds, CancellationToken cancellationToken = default)
    {
        if (orderedIds.Count == 0)
        {
            return Task.CompletedTask;
        }

        return connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                // One context and one transaction for the whole batch. Reordering twenty tabs must
                // not be twenty connection opens and twenty commits; EF translates the statement once and reuses it.
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                for (var index = 0; index < orderedIds.Count; index++)
                {
                    var noteId = orderedIds[index];
                    var tabOrder = index;
                    await context.Notes
                        .Where(n => n.Id == noteId)
                        .ExecuteUpdateAsync(setters => setters.SetProperty(n => n.TabOrder, tabOrder), token);
                }

                await transaction.CommitAsync(token);
            },
            cancellationToken);
    }

    public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
        connectionFactory.ExecuteAsync(
            async (context, token) =>
            {
                // A transaction around one statement looks redundant and is not: the cascade
                // deletes the attachment rows, so this is two tables changing and it must be all
                // or nothing.
                await using var transaction = await context.Database.BeginTransactionAsync(token);

                await context.Notes.Where(n => n.Id == id).ExecuteDeleteAsync(token);

                await transaction.CommitAsync(token);
            },
            cancellationToken);

    private static int ClampLimit(int limit) =>
        limit <= 0 ? AppConstants.NOTE_LIST_PAGE_SIZE : Math.Min(limit, AppConstants.NOTE_LIST_PAGE_SIZE);

    /// <summary>The folder a scope binds, checked before any query runs.</summary>
    /// <exception cref="ArgumentException">A folder scope without a folder id.</exception>
    private static Guid? ScopeFolderId(NoteListScope scope) =>
        scope.Kind != NoteListScopeKind.Folder ? null
        : scope.FolderId ?? throw new ArgumentException("A folder scope needs a folder id.", nameof(scope));

    private static int ClampTitleLimit(int limit) =>
        limit <= 0 ? AppConstants.MAX_TITLE_MATCHES : Math.Min(limit, AppConstants.NOTE_LIST_PAGE_SIZE);

    /// <summary>The notes a scope covers; <paramref name="folderId"/> is the one <see cref="ScopeFolderId"/> checked.</summary>
    /// <remarks>
    /// Unfiled is no folder, or a folder id naming no folder, so a dangling id never hides a note. One folder's notes
    /// walk <c>ix_notes_folder</c> newest first.
    /// </remarks>
    private static IQueryable<NoteEntity> InScope(NotPadDbContext context, NoteListScopeKind kind, Guid? folderId) => kind switch
    {
        NoteListScopeKind.Unfiled => context.Notes.Where(n => n.FolderId == null || !context.NoteFolders.Any(f => f.Id == n.FolderId)),
        NoteListScopeKind.Folder => context.Notes.Where(n => n.FolderId == folderId),
        _ => context.Notes
    };

    /// <summary>The rows of the open tabs, found through <c>ix_notes_open_tab</c>.</summary>
    /// <remarks>
    /// <c>is_open</c> is compared with a bound value rather than tested bare: SQLite seeks the index only for an
    /// equality, and a bare test scans every row, reaching a column stored after the body through every body's overflow pages.
    /// </remarks>
    private static IQueryable<NoteEntity> OpenNotes(NotPadDbContext context) =>
        context.Notes.Where(n => n.IsOpen == EF.Parameter(true));

    /// <summary>The body-free summary of a note, its attachments counted in the same statement; no snippet.</summary>
    private static Expression<Func<NoteEntity, NoteSummary>> ToSummary(NotPadDbContext context) =>
        n => new NoteSummary(
            n.Id,
            n.Title,
            n.LanguageId,
            n.UpdatedUtc,
            context.Attachments.Count(a => a.NoteId == n.Id),
            n.LinkedFilePath != null,
            null,
            n.FolderId);

    /// <summary>
    /// The searched list. Title matches rank first. The page is cut before any snippet work, so only the rows shown
    /// pay for <c>lower(content)</c>. SQLite's <c>lower()</c> and <c>LIKE</c> both fold ASCII only, so the term folded
    /// the same way (<see cref="FoldAsciiCase"/>) is found in <c>lower(content)</c> exactly where LIKE matched.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The match source is the first of title and body that matches. It is computed once per note: it is a result column
    /// and the leading sort key, which SQLite evaluates once, and the page is cut over every note with the misses ranked
    /// last rather than filtered by a <c>WHERE</c> that would run each <c>LIKE</c> over a body a second time. The misses
    /// that reach the page are dropped here, so the hits, their order, the limit and the offset are what filtering first
    /// would give.
    /// </para>
    /// <para>
    /// The scope filters before the page is cut, so a page is always full when enough notes in the scope match. The second
    /// read fetches the page's summaries and snippets by id; a note deleted between the two reads drops out of the page.
    /// </para>
    /// </remarks>
    private static async Task<IReadOnlyList<NoteSummary>> SearchSummariesAsync(
        NotPadDbContext context, IQueryable<NoteEntity> notes, SearchTerm term, int limit, int offset, CancellationToken cancellationToken)
    {
        var pattern = term.Pattern;
        var page = await notes
            .Select(n => new
            {
                n.Id,
                n.UpdatedUtc,
                Source = EF.Functions.Like(n.Title, pattern, LIKE_ESCAPE) ? TITLE_MATCH
                    : EF.Functions.Like(n.Content, pattern, LIKE_ESCAPE) ? BODY_MATCH
                    : NO_MATCH
            })
            .OrderBy(m => m.Source)
            .ThenByDescending(m => m.UpdatedUtc)
            .ThenBy(m => m.Id)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);

        page.RemoveAll(m => m.Source == NO_MATCH);
        if (page.Count == 0)
        {
            return [];
        }

        List<Guid> pageIds = [.. page.Select(m => m.Id)];
        List<Guid> bodyHitIds = [.. page.Where(m => m.Source == BODY_MATCH).Select(m => m.Id)];
        var foldedTerm = FoldAsciiCase(term.Text);

        var rows = await context.Notes
            .Where(n => pageIds.Contains(n.Id))
            .Select(n => new
            {
                n.Id,
                n.Title,
                n.LanguageId,
                n.UpdatedUtc,
                AttachmentCount = context.Attachments.Count(a => a.NoteId == n.Id),
                HasLinkedFile = n.LinkedFilePath != null,
                n.FolderId,
                MatchIndex = bodyHitIds.Contains(n.Id) ? n.Content.ToLower().IndexOf(foldedTerm) : (int?)null,
                Excerpt = bodyHitIds.Contains(n.Id)
                    ? n.Content.Substring(
                        Math.Max(0, n.Content.ToLower().IndexOf(foldedTerm) - SearchPattern.SNIPPET_LEAD_CHARS),
                        SearchPattern.SNIPPET_LENGTH_CHARS)
                    : null
            })
            .ToDictionaryAsync(row => row.Id, cancellationToken);

        List<NoteSummary> summaries = [];
        foreach (var hit in page)
        {
            if (rows.TryGetValue(hit.Id, out var row))
            {
                summaries.Add(new NoteSummary(
                    row.Id,
                    row.Title,
                    row.LanguageId,
                    row.UpdatedUtc,
                    row.AttachmentCount,
                    row.HasLinkedFile,
                    BuildSnippet(row.MatchIndex, row.Excerpt),
                    row.FolderId));
            }
        }

        return summaries;
    }

    /// <summary>
    /// The term trimmed and its <c>LIKE</c> pattern, or null when there is no term and the caller should run the
    /// index-ordered query. The list and its count both take it from here, so they cannot drift apart. An over-long term
    /// gets an empty pattern, which LIKE matches against nothing but empty text.
    /// </summary>
    private static SearchTerm? ParseSearchTerm(string? term)
    {
        if (string.IsNullOrWhiteSpace(term))
        {
            return null;
        }

        var trimmed = term.Trim();
        var pattern = trimmed.Length > SearchPattern.MAX_SEARCH_TERM_CHARS ? string.Empty : LIKE_ANY + LikePattern.Escape(trimmed) + LIKE_ANY;
        return new SearchTerm(trimmed, pattern);
    }

    /// <summary><paramref name="text"/> case-folded the way SQLite's built-in <c>lower()</c> folds: ASCII letters only.</summary>
    /// <remarks>
    /// Lowered in full in C#, a term such as "Москва" would become "москва" and never be found in <c>lower(content)</c>,
    /// where SQLite leaves every non-ASCII letter as it is.
    /// </remarks>
    private static string FoldAsciiCase(string text) =>
        string.Create(text.Length, text, static (folded, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                folded[i] = char.IsAsciiLetterUpper(source[i]) ? char.ToLowerInvariant(source[i]) : source[i];
            }
        });

    /// <summary>One line of body text around a match; null when the body did not match or the match was not located.</summary>
    /// <param name="matchIndex">Where the term starts in the body, counted from 0; -1 when it was not found.</param>
    /// <param name="excerpt">The body text from the snippet's start, at most <see cref="SearchPattern.SNIPPET_LENGTH_CHARS"/> long.</param>
    private static string? BuildSnippet(int? matchIndex, string? excerpt) =>
        excerpt == null || matchIndex is not >= 0
            ? null
            : SearchPattern.BuildSnippet(
                excerpt,
                leadTrimmed: matchIndex > SearchPattern.SNIPPET_LEAD_CHARS,
                tailTrimmed: excerpt.Length >= SearchPattern.SNIPPET_LENGTH_CHARS);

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

    private static Note MapNote(NoteEntity row) => new()
    {
        Id = row.Id,
        Title = row.Title,
        Content = row.Content,
        LanguageId = row.LanguageId,
        LinkedFilePath = row.LinkedFilePath,
        EncodingName = row.EncodingName,
        WordWrap = row.WordWrap,
        IsOpen = row.IsOpen,
        TabOrder = row.TabOrder,
        CaretOffset = row.CaretOffset,
        CreatedUtc = row.CreatedUtc,
        UpdatedUtc = row.UpdatedUtc,
        Folds = row.Folds,
        Formatting = row.Formatting,
        TitleIsAuto = row.TitleIsAuto,
        FolderId = row.FolderId,
        SpellCheck = row.SpellCheck,
        LineFunctions = row.LineFunctions
    };

    private static NoteEntity ToEntity(Note note) => new()
    {
        Id = note.Id,
        Title = note.Title,
        Content = note.Content,
        LanguageId = note.LanguageId,
        LinkedFilePath = note.LinkedFilePath,
        EncodingName = note.EncodingName,
        WordWrap = note.WordWrap,
        IsOpen = note.IsOpen,
        TabOrder = note.TabOrder,
        CaretOffset = note.CaretOffset,
        CreatedUtc = note.CreatedUtc,
        UpdatedUtc = note.UpdatedUtc,
        Folds = note.Folds,
        Formatting = note.Formatting,
        TitleIsAuto = note.TitleIsAuto,
        FolderId = note.FolderId,
        SpellCheck = note.SpellCheck,
        LineFunctions = note.LineFunctions
    };

    private static Task<int> WriteTitleAsync(
        IQueryable<NoteEntity> rows,
        string title,
        bool isAutomatic,
        DateTime updatedUtc,
        CancellationToken cancellationToken) =>
        rows.ExecuteUpdateAsync(
            setters => setters
                .SetProperty(n => n.Title, title)
                .SetProperty(n => n.TitleIsAuto, isAutomatic)
                .SetProperty(n => n.UpdatedUtc, updatedUtc),
            cancellationToken);

    /// <summary>Runs a one-column metadata update, stamping <c>updated_utc</c>, and returns the rows it affected.</summary>
    private Task<int> ExecuteMetadataAsync(
        Guid id,
        DateTime updatedUtc,
        Action<UpdateSettersBuilder<NoteEntity>> setValue,
        CancellationToken cancellationToken) =>
        connectionFactory.ExecuteAsync(
            (context, token) => context.Notes
                .Where(n => n.Id == id)
                .ExecuteUpdateAsync(
                    setters =>
                    {
                        setValue(setters);
                        setters.SetProperty(n => n.UpdatedUtc, updatedUtc);
                    },
                    token),
            cancellationToken);

    /// <summary>A search term and the <c>LIKE</c> pattern it is bound as.</summary>
    /// <param name="Text">The term, trimmed.</param>
    /// <param name="Pattern">The term escaped and wrapped in wildcards, or empty when the term is too long to search for.</param>
    private readonly record struct SearchTerm(string Text, string Pattern);
}
