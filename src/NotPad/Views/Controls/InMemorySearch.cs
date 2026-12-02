using NotPad.Core.LargeFiles;

namespace NotPad.Views.Controls;

/// <summary>
/// The in-memory search backend for a normal note: a synchronous <see cref="PlainTextSearch"/> over the
/// note's buffer, wrapped in the <see cref="IEditorSearch"/> async shape (every call completes at once).
/// </summary>
internal sealed class InMemorySearch(IEditorDocument document) : IEditorSearch
{
    public bool IsDiskBacked => false;

    public bool HasUnsavedEdits => false;

    public bool SupportsRangeReplace => true;

    public bool SupportsPatterns => true;

    public ValueTask<SearchHit?> FindAsync(
        string query, long fromLine, int fromColumn, bool forward, FindOptions options, SearchScope scope, CancellationToken cancellationToken)
    {
        PlainTextSearch.Match? match = scope.WholeDocument
            ? (forward
                ? PlainTextSearch.FindNext(document, query, fromLine, fromColumn, options)
                : PlainTextSearch.FindPrevious(document, query, fromLine, fromColumn, options))
            : (forward
                ? PlainTextSearch.FindNextInRange(document, query, fromLine, fromColumn, scope.StartLine, scope.EndLine, options)
                : PlainTextSearch.FindPreviousInRange(document, query, fromLine, fromColumn, scope.StartLine, scope.EndLine, options));

        var hit = match is { } m ? new SearchHit(m.Line, m.Column, m.Length) : (SearchHit?)null;
        return ValueTask.FromResult(hit);
    }

    public ValueTask<long> CountAsync(string query, FindOptions options, SearchScope scope, CancellationToken cancellationToken)
    {
        var count = scope.WholeDocument
            ? PlainTextSearch.Count(document, query, options)
            : PlainTextSearch.CountInRange(document, query, scope.StartLine, scope.EndLine, options);
        return ValueTask.FromResult((long)count);
    }

    public ValueTask<int> ReplaceAllAsync(
        string query, string replacement, FindOptions options, SearchScope scope, CancellationToken cancellationToken)
    {
        var count = scope.WholeDocument
            ? PlainTextSearch.ReplaceAll(document, query, replacement, options)
            : PlainTextSearch.ReplaceAllInRange(document, query, replacement, scope.StartLine, scope.EndLine, options);
        return ValueTask.FromResult(count);
    }
}
