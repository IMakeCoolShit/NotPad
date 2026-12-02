using System.Globalization;

namespace NotPad.Core.Spelling;

/// <summary>
/// Finds the words on a line that are worth spell-checking. Pure: no dictionary, no allocation beyond the iterator.
/// </summary>
/// <remarks>
/// A word is a run of letters, with an apostrophe (<c>'</c> or <c>’</c>) allowed between two letters, so
/// "don't" is one word. Tokens that are probably not prose are skipped rather than squiggled:
/// <list type="bullet">
/// <item>shorter than two letters;</item>
/// <item>touching a digit, <c>_</c>, <c>@</c>, <c>/</c>, <c>\</c>, or a <c>.</c> joined to another letter (an
/// identifier, e-mail, path, domain or file name);</item>
/// <item>ALL CAPS (acronyms) or with a capital after the first letter (camelCase, PascalCase).</item>
/// </list>
/// Only the first <c>maxChars</c> chars are scanned; a word cut by that limit is not returned.
/// </remarks>
internal static class SpellingTokenizer
{
    private const char APOSTROPHE = '\'';
    private const char RIGHT_QUOTE = '’';

    /// <summary>The checkable words in the first <paramref name="maxChars"/> chars of <paramref name="line"/>.</summary>
    public static IEnumerable<WordSpan> Scan(string line, int maxChars)
    {
        var limit = Math.Min(line.Length, Math.Max(0, maxChars));
        var i = 0;
        while (i < limit)
        {
            if (!IsWordChar(line[i]))
            {
                i++;
                continue;
            }

            var start = i;
            while (i < limit && (IsWordChar(line[i]) || (IsApostrophe(line[i]) && i + 1 < limit && IsWordChar(line[i + 1]))))
            {
                i++;
            }

            var cut = i == limit && limit < line.Length && (IsWordChar(line[limit]) || IsApostrophe(line[limit]));
            if (!cut && IsCheckable(line, start, i))
            {
                yield return new WordSpan(start, i - start);
            }
        }
    }

    private static bool IsCheckable(string line, int start, int end)
    {
        if (end - start < 2 || TouchesNonProse(line, start, end))
        {
            return false;
        }

        var allCaps = true;
        for (var i = start; i < end; i++)
        {
            var c = line[i];
            if (char.IsLower(c))
            {
                allCaps = false;
            }
            else if (i > start && char.IsUpper(c))
            {
                return false;   // camelCase / PascalCase inner capital (or ALL CAPS, which is skipped too)
            }
        }

        return !allCaps;
    }

    /// <summary>True when the char before or after the word marks it as part of an identifier, address or path.</summary>
    private static bool TouchesNonProse(string line, int start, int end)
    {
        if (start > 0)
        {
            var before = line[start - 1];
            if (IsJoiner(before) || (before == '.' && start > 1 && char.IsLetterOrDigit(line[start - 2])))
            {
                return true;
            }
        }

        if (end < line.Length)
        {
            var after = line[end];
            if (IsJoiner(after) || (after is '.' or ':' && end + 1 < line.Length && (char.IsLetterOrDigit(line[end + 1]) || line[end + 1] == '/')))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsJoiner(char c) => char.IsDigit(c) || c is '_' or '@' or '/' or '\\';

    private static bool IsApostrophe(char c) => c is APOSTROPHE or RIGHT_QUOTE;

    /// <summary>A letter, or a combining mark that belongs to the letter before it (a decomposed "é").</summary>
    private static bool IsWordChar(char c) =>
        char.IsLetter(c) || CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark;
}
