namespace NotPad.Core.LargeFiles;

/// <summary>Where a find/replace runs: the whole document, or a range of whole lines ("in selection").</summary>
internal readonly record struct SearchScope(bool WholeDocument, long StartLine, long EndLine)
{
    /// <summary>The whole document.</summary>
    public static readonly SearchScope All = new(true, 0, long.MaxValue);

    /// <summary>Only the lines <paramref name="startLine"/>..<paramref name="endLine"/>.</summary>
    public static SearchScope Range(long startLine, long endLine) => new(false, startLine, endLine);
}

/// <summary>
/// The search backend behind the one find bar. A normal note searches its in-memory buffer; a huge file
/// searches the saved file on disk. Both present the same async shape (an in-memory search completes
/// synchronously via a completed <see cref="ValueTask"/>), so the find bar drives either identically.
/// </summary>
internal interface IEditorSearch
{
    /// <summary>True when the search runs against the file on disk, which requires the buffer be saved first.</summary>
    public bool IsDiskBacked { get; }

    /// <summary>True when there are edits not yet written to the file the disk search reads.</summary>
    public bool HasUnsavedEdits { get; }

    /// <summary>True when replace can be limited to a range (in-memory yes; disk-backed no, for now).</summary>
    public bool SupportsRangeReplace { get; }

    /// <summary>
    /// True when Whole word and Regex are available. A huge file is searched as a byte stream and supports only
    /// plain text, so its find bar disables both.
    /// </summary>
    public bool SupportsPatterns { get; }

    /// <summary>
    /// The next/previous match from a caret, within a scope. Null when there is none. The caller validates the
    /// query with <see cref="FindPattern.TryCreate"/> first; an invalid pattern throws <see cref="ArgumentException"/>,
    /// and a pattern that runs too long throws <see cref="System.Text.RegularExpressions.RegexMatchTimeoutException"/>.
    /// </summary>
    public ValueTask<SearchHit?> FindAsync(
        string query, long fromLine, int fromColumn, bool forward, FindOptions options,
        SearchScope scope, CancellationToken cancellationToken);

    /// <summary>How many times the query appears within a scope (same validation and timeout rules as <see cref="FindAsync"/>).</summary>
    public ValueTask<long> CountAsync(string query, FindOptions options, SearchScope scope, CancellationToken cancellationToken);

    /// <summary>
    /// Replaces every match within a scope; returns how many. Returns -1 when the scope is unsupported. On a
    /// timeout nothing is replaced. In regex mode <c>$1</c> in <paramref name="replacement"/> inserts group 1.
    /// A disk-backed replace throws <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/> when the
    /// file cannot be rewritten, or is busy with another save or replace.
    /// </summary>
    public ValueTask<int> ReplaceAllAsync(
        string query, string replacement, FindOptions options, SearchScope scope, CancellationToken cancellationToken);
}
