using System.Collections.Frozen;
using System.Text;

namespace NotPad.Core.Spelling;

/// <summary>
/// The user's own words (<see cref="AppConstants.USER_DICTIONARY_FILE_NAME"/>): UTF-8, one word per line,
/// sorted. Reading and writing the format only; the checker owns the file's lifecycle.
/// </summary>
internal static class UserDictionary
{
    /// <summary>The longest file worth reading: every word at full length, four bytes a char, plus line breaks.</summary>
    private const long MAX_FILE_BYTES = (long)AppConstants.MAX_USER_WORDS * (AppConstants.MAX_USER_WORD_LENGTH * 4 + 2);

    private static readonly UTF8Encoding _strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Reads the file. A missing file is an empty dictionary. A file that is too large or not valid UTF-8 is also
    /// empty, with <c>Unreadable</c> set so the checker backs it up before replacing it. Lines are trimmed; a non-blank
    /// line that is still not a word is dropped and also sets <c>Unreadable</c>. At most
    /// <see cref="AppConstants.MAX_USER_WORDS"/> words are kept.
    /// </summary>
    /// <exception cref="IOException">The file exists but could not be read now (locked by antivirus or a sync client).</exception>
    /// <exception cref="UnauthorizedAccessException">The file exists but may not be read.</exception>
    /// <remarks>
    /// A file that cannot be <i>opened</i> is not corrupt: it is reported, not treated as empty, so the caller never
    /// replaces a word list it simply could not see.
    /// </remarks>
    public static (FrozenSet<string> Words, bool Unreadable) Load(string path)
    {
        string text;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return (FrozenSet<string>.Empty, false);
            }

            if (info.Length > MAX_FILE_BYTES)
            {
                return (FrozenSet<string>.Empty, true);
            }

            text = _strictUtf8.GetString(File.ReadAllBytes(path));
        }
        catch (DecoderFallbackException)
        {
            return (FrozenSet<string>.Empty, true);
        }

        HashSet<string> words = new(StringComparer.Ordinal);
        var rejected = false;
        foreach (var raw in text.Split('\n'))
        {
            // Trim, not just the '\r': a hand-edited "word " is still the user's word.
            var word = raw.TrimStart('﻿').Trim();
            if (word.Length == 0)
            {
                continue;
            }

            if (!IsValidWord(word))
            {
                // The next add rewrites the file from the kept words, so a line that cannot be kept needs the backup.
                rejected = true;
                continue;
            }

            words.Add(word);
            if (words.Count >= AppConstants.MAX_USER_WORDS)
            {
                break;
            }
        }

        return (words.ToFrozenSet(StringComparer.Ordinal), rejected);
    }

    /// <summary>True for 1 to <see cref="AppConstants.MAX_USER_WORD_LENGTH"/> chars with no whitespace or control chars.</summary>
    public static bool IsValidWord(string? word)
    {
        if (string.IsNullOrEmpty(word) || word.Length > AppConstants.MAX_USER_WORD_LENGTH)
        {
            return false;
        }

        foreach (var c in word)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The file text: the words sorted ordinally, one per line, each line ending in <c>\n</c>.</summary>
    public static string Serialize(IEnumerable<string> words)
    {
        var sorted = words.ToList();
        sorted.Sort(StringComparer.Ordinal);
        var builder = new StringBuilder();
        foreach (var word in sorted)
        {
            builder.Append(word).Append('\n');
        }

        return builder.ToString();
    }
}
