using System.Globalization;
using System.Text.RegularExpressions;

namespace NotPad.Views.Controls;

/// <summary>
/// Parses the <c>[name]</c> attachment links that a note's plain text carries. Pure text work with no
/// editor dependency, so both the custom editor and any colorizer can share it: a link is a rendering
/// of the text, not a property of it, and copying one out yields the bare <c>[name]</c>.
/// </summary>
internal static partial class AttachmentLink
{
    [GeneratedRegex(@"^(?<name>.*?)\s*@\s*(?<t>(?:\d+:)?[0-5]?\d:[0-5]\d)$", RegexOptions.CultureInvariant)]
    private static partial Regex TimestampSuffix();

    /// <summary>
    /// Splits a link's inner text into the attachment name and an optional moment: <c>Recording1</c>
    /// from <c>Recording1 @ 01:42</c>, with the time as milliseconds. A link with no <c>@ time</c>
    /// suffix is all name. The time is <c>mm:ss</c> or <c>h:mm:ss</c>.
    /// </summary>
    public static (string Name, long? PositionMs) ParseLink(string inner)
    {
        var match = TimestampSuffix().Match(inner);
        if (!match.Success)
        {
            return (inner.Trim(), null);
        }

        var name = match.Groups["name"].Value.Trim();
        if (name.Length == 0)
        {
            return (inner.Trim(), null);
        }

        return (name, ParseTime(match.Groups["t"].Value));
    }

    private static long? ParseTime(string text)
    {
        var parts = text.Split(':');
        long seconds = 0;
        foreach (var part in parts)
        {
            if (!long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return null;
            }

            seconds = (seconds * 60) + value;
        }

        return seconds * 1000;
    }

    /// <summary>Every bracketed, non-empty, single-line span in <paramref name="text"/>.</summary>
    public static IEnumerable<(int Start, int Length, string Name)> Scan(string text)
    {
        var index = 0;
        while (index < text.Length)
        {
            var open = text.IndexOf('[', index);
            if (open < 0)
            {
                yield break;
            }

            var close = text.IndexOf(']', open + 1);
            if (close < 0)
            {
                yield break;
            }

            var name = text.Substring(open + 1, close - open - 1);
            if (name.Length > 0 && !name.Contains('[', StringComparison.Ordinal))
            {
                yield return (open, close - open + 1, name);
            }

            index = close + 1;
        }
    }
}
