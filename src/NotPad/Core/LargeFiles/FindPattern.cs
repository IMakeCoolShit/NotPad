using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;

namespace NotPad.Core.LargeFiles;

/// <summary>
/// A validated find-bar query: a plain substring, a whole-word match, or a regular expression, matched within
/// one line at a time.
/// </summary>
/// <remarks>
/// A plain query without "Whole word" builds no <see cref="Regex"/> at all and is found with
/// <see cref="string.IndexOf(string, int, StringComparison)"/>, which is the fast path the find bar always had.
/// Every other mode compiles one interpreted regex with a per-match timeout. Interpreted rather than
/// <see cref="RegexOptions.Compiled"/>, because a pattern is typed a keystroke at a time and thrown away, so a
/// JIT compile per keystroke would cost more than it saves. A slow pattern throws
/// <see cref="RegexMatchTimeoutException"/> out of <see cref="Matches"/>, and the caller stops and says so.
/// </remarks>
internal sealed class FindPattern
{
    /// <summary>The message for a query that tries to match across a line break.</summary>
    public const string MULTILINE_ERROR = "Patterns match within one line.";

    private const string WORD_BEFORE = @"(?<![\p{L}\p{N}_])";
    private const string WORD_AFTER = @"(?![\p{L}\p{N}_])";

    private readonly Regex? _regex;
    private readonly StringComparison _comparison;

    private FindPattern(string query, FindOptions options, Regex? regex)
    {
        Query = query;
        Options = options;
        _regex = regex;
        _comparison = options.MatchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    }

    /// <summary>The query as typed.</summary>
    public string Query { get; }

    /// <summary>The options it was built with.</summary>
    public FindOptions Options { get; }

    /// <summary>
    /// Validates a query and builds its matcher. An empty query returns false with no error (nothing to search);
    /// an invalid one returns false with a message to show. Never throws.
    /// </summary>
    public static bool TryCreate(string query, FindOptions options, [NotNullWhen(true)] out FindPattern? pattern, out string? error)
    {
        pattern = null;
        error = null;
        if (string.IsNullOrEmpty(query))
        {
            return false;
        }

        if (query.Contains('\n') || query.Contains('\r') || (options.UseRegex && HasLineBreakEscape(query)))
        {
            error = MULTILINE_ERROR;
            return false;
        }

        if (!options.IsPattern)
        {
            pattern = new FindPattern(query, options, null);
            return true;
        }

        var body = options.UseRegex ? query : Regex.Escape(query);
        if (options.WholeWord)
        {
            body = options.UseRegex ? WORD_BEFORE + "(?:" + body + ")" + WORD_AFTER : WORD_BEFORE + body + WORD_AFTER;
        }

        var flags = RegexOptions.CultureInvariant | (options.MatchCase ? RegexOptions.None : RegexOptions.IgnoreCase);
        try
        {
            var regex = new Regex(body, flags, TimeSpan.FromMilliseconds(AppConstants.REGEX_MATCH_TIMEOUT_MS));
            pattern = new FindPattern(query, options, regex);
            return true;
        }
        catch (ArgumentException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Every non-empty, non-overlapping match in <paramref name="line"/> that starts at or after
    /// <paramref name="startColumn"/>. Zero-length regex matches (<c>^</c>, <c>a*</c>) are skipped.
    /// A pattern that runs past its timeout throws <see cref="RegexMatchTimeoutException"/>.
    /// </summary>
    public IEnumerable<SearchHitInLine> Matches(string line, int startColumn = 0)
    {
        if (startColumn < 0 || startColumn > line.Length)
        {
            yield break;
        }

        if (_regex == null)
        {
            var index = line.IndexOf(Query, startColumn, _comparison);
            while (index >= 0)
            {
                yield return new SearchHitInLine(index, Query.Length);
                var next = index + Query.Length;
                index = next <= line.Length ? line.IndexOf(Query, next, _comparison) : -1;
            }

            yield break;
        }

        foreach (var match in RegexMatches(line, startColumn))
        {
            yield return new SearchHitInLine(match.Index, match.Length);
        }
    }

    /// <summary>
    /// True when a match starts exactly at <paramref name="column"/> with exactly <paramref name="length"/> chars;
    /// used to check that the current selection is still a match before replacing it. <paramref name="match"/> is
    /// the regex match in pattern modes, null in plain mode.
    /// </summary>
    public bool TryMatchAt(string line, int column, int length, out Match? match)
    {
        match = null;
        if (column < 0 || length <= 0 || column + length > line.Length)
        {
            return false;
        }

        if (_regex == null)
        {
            return length == Query.Length && string.Compare(line, column, Query, 0, length, _comparison) == 0;
        }

        var candidate = _regex.Match(line, column);
        if (!candidate.Success || candidate.Index != column || candidate.Length != length)
        {
            return false;
        }

        match = candidate;
        return true;
    }

    /// <summary>
    /// The text that replaces the match at (<paramref name="column"/>, <paramref name="length"/>). In regex mode
    /// <c>$1</c> / <c>${name}</c> expand through <see cref="Match.Result"/>; in plain and whole-word mode the
    /// replacement is literal, <c>$</c> included. Returns null when the span is not a match (the caller skips it).
    /// </summary>
    public string? Expand(string line, int column, int length, string replacement)
    {
        if (!TryMatchAt(line, column, length, out var match))
        {
            return null;
        }

        return Options.UseRegex && match != null ? match.Result(replacement) : replacement;
    }

    /// <summary>
    /// <paramref name="line"/> with every match from <see cref="Matches"/> replaced, and how many there were.
    /// The replacement is expanded per match in regex mode and literal otherwise. Each replacement is added to
    /// <paramref name="spans"/> when given.
    /// </summary>
    public (string Text, int Count) ReplaceInLine(
        string line, string replacement, List<(int Start, int Length, int NewLength)>? spans = null)
    {
        if (_regex == null)
        {
            var hits = 0;
            foreach (var hit in Matches(line))
            {
                hits++;
                spans?.Add((hit.Column, hit.Length, replacement.Length));
            }

            return hits == 0 ? (line, 0) : (line.Replace(Query, replacement, _comparison), hits);
        }

        StringBuilder? builder = null;
        var copied = 0;
        var count = 0;
        foreach (var match in RegexMatches(line, 0))
        {
            builder ??= new StringBuilder(line.Length + replacement.Length);
            builder.Append(line, copied, match.Index - copied);
            var text = Options.UseRegex ? match.Result(replacement) : replacement;
            builder.Append(text);
            spans?.Add((match.Index, match.Length, text.Length));
            copied = match.Index + match.Length;
            count++;
        }

        if (builder == null)
        {
            return (line, 0);
        }

        builder.Append(line, copied, line.Length - copied);
        return (builder.ToString(), count);
    }

    private IEnumerable<Match> RegexMatches(string line, int startColumn)
    {
        // NextMatch steps one char past an empty match, so a zero-length pattern cannot loop forever.
        for (var match = _regex!.Match(line, startColumn); match.Success; match = match.NextMatch())
        {
            if (match.Length > 0)
            {
                yield return match;
            }
        }
    }

    /// <summary>True when a regex query spells a line break as an escape (<c>\n</c>, <c>\r</c>); <c>\\n</c> is a literal backslash.</summary>
    private static bool HasLineBreakEscape(string query)
    {
        for (var i = 0; i < query.Length - 1; i++)
        {
            if (query[i] != '\\')
            {
                continue;
            }

            var next = query[i + 1];
            if (next is 'n' or 'r')
            {
                return true;
            }

            i++;   // skip the escaped char, so "\\n" is a backslash then 'n'
        }

        return false;
    }
}
