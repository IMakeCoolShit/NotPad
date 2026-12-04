using Microsoft.EntityFrameworkCore;
using NotPad.Core.Data.Ef;
using NotPad.Core.Models;

namespace NotPad.Core.Data;

internal sealed partial class NoteRepository
{
    /// <summary>A search hit in the title. Ranks first and carries no snippet.</summary>
    private const int TITLE_MATCH = 1;

    /// <summary>A search hit in the body only. Ranks after every title hit and carries a snippet.</summary>
    private const int BODY_MATCH = 2;

    /// <summary>No search hit. Ranks after every hit, so a page cut over all notes holds the hits first.</summary>
    private const int NO_MATCH = 3;

    /// <summary>
    /// The searched list. Title matches rank first. The page is cut before any snippet work, so only the rows shown
    /// pay for <c>lower(content)</c>. SQLite's <c>lower()</c> and <c>LIKE</c> both fold ASCII only, so the term folded
    /// the same way (<see cref="FoldAsciiCase"/>) is found in <c>lower(content)</c> exactly where LIKE matched.
    /// </summary>
    /// <remarks>
    /// The match source (title, then body) is a result column and the leading sort key, so SQLite evaluates each
    /// <c>LIKE</c> once; misses rank last and are dropped here, giving the same page as filtering first. The scope filters
    /// before the page is cut. A second read fetches the page's summaries and snippets by id.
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
    /// gets an empty pattern and <see cref="SearchTerm.MatchesNothing"/>; the callers must not bind it, since LIKE '' matches
    /// every empty note.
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

    /// <summary>A search term and the <c>LIKE</c> pattern it is bound as.</summary>
    /// <param name="Text">The term, trimmed.</param>
    /// <param name="Pattern">The term escaped and wrapped in wildcards, or empty when the term is too long to search for.</param>
    private readonly record struct SearchTerm(string Text, string Pattern)
    {
        /// <summary>True when the term was too long to search for, so the list is empty and the count zero.</summary>
        public bool MatchesNothing => Pattern.Length == 0;
    }
}
