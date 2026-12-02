namespace NotPad.Core.Notes;

/// <summary>Splits text into lines exactly as the editor numbers them: at <c>\r\n</c>, <c>\r</c> or <c>\n</c>.</summary>
/// <remarks>
/// <c>MemoryExtensions.EnumerateLines</c> was rejected because it also breaks at form feed, NEL and the Unicode
/// line and paragraph separators, which the editor's document does not; a line index (todo toggle, link jump) would
/// then point at the wrong line in a note containing any of them.
/// </remarks>
internal static class TextLines
{
    /// <summary>Each line's start and length (line break excluded), for the lines starting within the first <paramref name="maxChars"/>.</summary>
    /// <remarks>A line running past <paramref name="maxChars"/> is cut there. Text ending in a break yields a final empty line, as in the editor.</remarks>
    public static IEnumerable<(int Start, int Length)> Enumerate(string text, int maxChars = int.MaxValue)
    {
        var limit = Math.Min(text.Length, Math.Max(0, maxChars));
        var start = 0;
        while (true)
        {
            var end = start;
            while (end < limit && text[end] != '\r' && text[end] != '\n')
            {
                end++;
            }

            yield return (start, end - start);

            if (end >= limit)
            {
                yield break;
            }

            start = end + (text[end] == '\r' && end + 1 < text.Length && text[end + 1] == '\n' ? 2 : 1);
            if (start > limit)
            {
                yield break;
            }
        }
    }

    /// <summary>The start and length (line break excluded) of zero-based line <paramref name="lineIndex"/>.</summary>
    public static bool TryGetLineRange(string text, int lineIndex, out int start, out int length)
    {
        if (lineIndex >= 0)
        {
            var index = 0;
            foreach (var line in Enumerate(text))
            {
                if (index++ == lineIndex)
                {
                    (start, length) = line;
                    return true;
                }
            }
        }

        start = 0;
        length = 0;
        return false;
    }
}
