using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;

namespace NotPad.Core.Data;

/// <summary>LINQ over the <c>notes</c> table through Entity Framework. No SQL text anywhere.</summary>
/// <remarks>
/// Every value is a bound parameter; the search term is a <c>LIKE</c> pattern escaped in C# first. Every method runs on
/// the thread pool through <see cref="NotPadDbContextFactory.ExecuteAsync{T}"/> (search through
/// <see cref="NotPadDbContextFactory.ExecuteReadInterruptibleAsync{T}"/>), because the provider's async members are
/// synchronous underneath. Nothing reads a row in order to write it back.
/// </remarks>
internal sealed partial class NoteRepository(NotPadDbContextFactory connectionFactory) : INoteRepository
{
    /// <summary>The escape character of every <c>LIKE</c> here: the one <see cref="LikePattern.Escape"/> escapes with.</summary>
    private const string LIKE_ESCAPE = "\\";

    /// <summary>The <c>LIKE</c> wildcard for any run of characters.</summary>
    private const string LIKE_ANY = "%";

    /// <summary>The line break an append puts after a body that does not already end with one.</summary>
    private const string LINE_FEED = "\n";

    /// <summary>True when the body holds only whitespace, zero-width characters and BOMs: blank by <c>NoteTitle</c>'s rule.</summary>
    /// <remarks>
    /// SQLite's one-argument <c>trim()</c> strips spaces only, so a body of line breaks never looked blank. Built by hand so
    /// the characters reach SQL as a constant: EF translates <c>trim(X, Y)</c> only from a constant array, and a captured
    /// field would be sent as a parameter.
    /// </remarks>
    private static readonly Expression<Func<NoteEntity, bool>> _contentIsBlank = BuildContentIsBlank();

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
            async (context, token) => await (OperatingSystem.IsWindows()
                    ? context.Notes.Where(n => EF.Functions.Collate(n.LinkedFilePath, NotPadDbContext.NOCASE) == linkedFilePath)
                    : context.Notes.Where(n => n.LinkedFilePath == linkedFilePath))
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
        if (search is { MatchesNothing: true })
        {
            return Task.FromResult<IReadOnlyList<NoteSummary>>([]);
        }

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
        if (search is { MatchesNothing: true })
        {
            return Task.FromResult(0);
        }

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

    /// <summary><c>n =&gt; n.Content.Trim(blank characters) == ""</c>, with the characters as a constant.</summary>
    private static Expression<Func<NoteEntity, bool>> BuildContentIsBlank()
    {
        char[] blankChars =
        [
            .. Enumerable.Range(char.MinValue, char.MaxValue + 1).Select(code => (char)code).Where(char.IsWhiteSpace),
            '\u200B', '\u200C', '\u200D', '\uFEFF'
        ];

        var note = Expression.Parameter(typeof(NoteEntity), "n");
        var trimmed = Expression.Call(
            Expression.Property(note, nameof(NoteEntity.Content)),
            typeof(string).GetMethod(nameof(string.Trim), [typeof(char[])])!,
            Expression.Constant(blankChars));

        return Expression.Lambda<Func<NoteEntity, bool>>(Expression.Equal(trimmed, Expression.Constant(string.Empty)), note);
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
}
