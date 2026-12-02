using System.Text;

namespace NotPad.Core.Data;

/// <summary>The search term limit and snippet shaping for note search.</summary>
internal static class SearchPattern
{
    /// <summary>Characters of text shown before a search match.</summary>
    internal const int SNIPPET_LEAD_CHARS = 30;

    /// <summary>Characters of text in a search snippet, lead included.</summary>
    internal const int SNIPPET_LENGTH_CHARS = 110;

    /// <summary>Longer terms match nothing rather than a truncated prefix; SQLite rejects LIKE patterns past 50 KB.</summary>
    internal const int MAX_SEARCH_TERM_CHARS = 10_000;

    private const char SNIPPET_ELLIPSIS = '…';

    /// <summary>
    /// One line of text around a match: whitespace runs collapsed to single spaces, with an ellipsis on each side
    /// that was cut.
    /// </summary>
    public static string BuildSnippet(string raw, bool leadTrimmed, bool tailTrimmed)
    {
        var builder = new StringBuilder(raw.Length + 2);
        if (leadTrimmed)
        {
            builder.Append(SNIPPET_ELLIPSIS);
        }

        var lastWasSpace = false;
        foreach (var c in raw)
        {
            var isSpace = char.IsWhiteSpace(c);
            if (!isSpace || !lastWasSpace)
            {
                builder.Append(isSpace ? ' ' : c);
            }

            lastWasSpace = isSpace;
        }

        if (tailTrimmed)
        {
            builder.Append(SNIPPET_ELLIPSIS);
        }

        return builder.ToString().Trim();
    }
}
