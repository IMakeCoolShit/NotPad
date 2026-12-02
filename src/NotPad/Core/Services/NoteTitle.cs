using System.Globalization;
using System.Text;

namespace NotPad.Core.Services;

/// <summary>Derives a note's title from its first line, so a list of notes is not a list of "Untitled".</summary>
/// <remarks>
/// A title is automatic while the row's <c>title_is_auto</c> flag is set; a rename and binding the note to a
/// file clear it. Derivation runs in <c>NoteService.SaveContentAsync</c>, so every writer follows one rule.
/// </remarks>
internal static class NoteTitle
{
    internal const int MAX_AUTO_TITLE_CHARS = 60;

    /// <summary>Only the start of a note is read; a title never needs more.</summary>
    internal const int SCAN_LIMIT_CHARS = 4096;

    private const char HEADING_MARKER = '#';

    private const int MAX_HEADING_LEVEL = 6;

    /// <summary>Zero-width characters and the BOM: <c>Trim</c> keeps them, and a line of nothing else would be an invisible title.</summary>
    private static readonly char[] _invisibleChars = ['\u200B', '\u200C', '\u200D', '\uFEFF'];

    private static readonly string[] _leadingMarkers = ["- [ ] ", "- [x] ", "- [X] ", "- ", "* ", "> "];

    /// <summary>The rule before headings were told apart from <c>#include</c>; kept only to recognise its titles (migration V7).</summary>
    private static readonly string[] _legacyLeadingMarkers = ["- [ ] ", "- [x] ", "- [X] ", "# ", "## ", "### ", "- ", "* ", "> "];

    /// <summary>The first non-blank line, without list or heading markers, or the placeholder.</summary>
    public static string FromContent(string content) => Derive(content, legacy: false);

    /// <summary>True when <paramref name="title"/> is what <paramref name="content"/> derives under the current or the previous rule.</summary>
    internal static bool IsDerivedFrom(string title, string content) =>
        string.Equals(title, Derive(content, legacy: false), StringComparison.Ordinal)
        || string.Equals(title, Derive(content, legacy: true), StringComparison.Ordinal);

    private static string Derive(string content, bool legacy)
    {
        var scanned = content.Length > SCAN_LIMIT_CHARS ? content[..SCAN_LIMIT_CHARS] : content;
        foreach (var rawLine in scanned.Split('\n'))
        {
            var line = legacy ? rawLine.Trim() : TrimBlank(rawLine);
            foreach (var marker in legacy ? _legacyLeadingMarkers : _leadingMarkers)
            {
                if (line.StartsWith(marker, StringComparison.Ordinal))
                {
                    line = line[marker.Length..].TrimStart();
                    break;
                }
            }

            line = legacy ? line.TrimStart(HEADING_MARKER).Trim() : TrimBlank(StripHeading(line));
            if (line.Length > 0)
            {
                return Shorten(CollapseWhitespace(line));
            }
        }

        return AppConstants.UNTITLED_NOTE_TITLE;
    }

    /// <summary>Drops a Markdown heading marker; <c>#include</c>, <c>#!</c> and <c>#tag</c> keep their <c>#</c>.</summary>
    private static string StripHeading(string line)
    {
        var count = 0;
        while (count < line.Length && line[count] == HEADING_MARKER)
        {
            count++;
        }

        var isHeading = count is > 0 and <= MAX_HEADING_LEVEL && (count == line.Length || char.IsWhiteSpace(line[count]));
        return isHeading ? line[count..] : line;
    }

    /// <summary>Trims whitespace and invisible characters from both ends.</summary>
    private static string TrimBlank(string text)
    {
        var start = 0;
        var end = text.Length;
        while (start < end && IsBlank(text[start]))
        {
            start++;
        }

        while (end > start && IsBlank(text[end - 1]))
        {
            end--;
        }

        return text[start..end];
    }

    private static bool IsBlank(char c) => char.IsWhiteSpace(c) || Array.IndexOf(_invisibleChars, c) >= 0;

    private static string CollapseWhitespace(string text)
    {
        var builder = new StringBuilder(text.Length);
        var lastWasSpace = false;
        foreach (var c in text)
        {
            var isSpace = char.IsWhiteSpace(c);
            if (!isSpace || !lastWasSpace)
            {
                builder.Append(isSpace ? ' ' : c);
            }

            lastWasSpace = isSpace;
        }

        return builder.ToString();
    }

    private static string Shorten(string text)
    {
        var limit = Math.Min(MAX_AUTO_TITLE_CHARS, AppConstants.MAX_TITLE_LENGTH);
        if (text.Length <= limit)
        {
            return text;
        }

        var cut = text.LastIndexOf(' ', limit - 1);
        var end = LastTextElementBoundary(text, cut > limit / 2 ? cut : limit - 1);
        return string.Concat(text.AsSpan(0, end).TrimEnd(), "…");
    }

    /// <summary>The last text-element boundary at or before <paramref name="limit"/>, so an emoji sequence or a combining mark is never split.</summary>
    private static int LastTextElementBoundary(string text, int limit)
    {
        var boundary = 0;
        while (boundary < text.Length)
        {
            var next = boundary + StringInfo.GetNextTextElementLength(text, boundary);
            if (next > limit)
            {
                break;
            }

            boundary = next;
        }

        return boundary;
    }
}
