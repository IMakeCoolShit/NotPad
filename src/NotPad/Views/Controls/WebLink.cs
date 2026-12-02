using System.Text.RegularExpressions;

namespace NotPad.Views.Controls;

/// <summary>Finds web addresses in a line of plain text so the editor can underline them and open one on Ctrl+click.</summary>
/// <remarks>
/// Only what <see cref="ToUri"/> accepts is reported, so anything underlined really opens. An
/// address carrying a <c>user@</c> part is refused: <c>www.bank.com@evil.test</c> reads as the bank
/// but goes to evil.test. Scanning runs on every visible line on every render, so it is linear in
/// the line length and ignores candidates longer than a real address.
/// </remarks>
internal static partial class WebLink
{
    private const string TRAILING_PUNCTUATION = ".,;:!?'\"";

    private const string WWW_PREFIX = "www.";

    private const string DEFAULT_SCHEME = "https://";

    /// <summary>Generous enough for signed cloud-storage and OAuth links; scanning is linear, so this only bounds pathological lines.</summary>
    private const int MAX_ADDRESS_CHARS = 65_536;

    // The lookbehind replaces \b so an address straight after CJK text still starts a link;
    // CJK and full-width punctuation ends one.
    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:https?://|www\.)[^\s<>""'`\[\]{}|\\^　-〿＀-･]+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex WebAddressCandidate();

    /// <summary>Every openable address in <paramref name="text"/>, without the sentence punctuation that commonly follows one.</summary>
    public static IEnumerable<(int Start, int Length, string Url)> Scan(string text)
    {
        foreach (Match match in WebAddressCandidate().Matches(text))
        {
            if (match.Length > MAX_ADDRESS_CHARS)
            {
                continue;
            }

            var url = TrimTrailing(match.Value);
            if (url.Length > WWW_PREFIX.Length && url.Contains('.', StringComparison.Ordinal) && ToUri(url) != null)
            {
                yield return (match.Index, url.Length, url);
            }
        }
    }

    /// <summary>The address at <paramref name="column"/>, or null. The character just past the end also counts, because the hit-test rounds to the nearer caret position.</summary>
    public static string? At(string text, int column)
    {
        foreach (var (start, length, url) in Scan(text))
        {
            if (column >= start && column <= start + length)
            {
                return url;
            }
        }

        return null;
    }

    /// <summary>An absolute http(s) URI with a real host and no user information, or null.</summary>
    public static Uri? ToUri(string url)
    {
        var candidate = url.StartsWith(WWW_PREFIX, StringComparison.OrdinalIgnoreCase) ? DEFAULT_SCHEME + url : url;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var isWeb = string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal);
        var hostOk = uri.Host.Length > 0 && !uri.Host.StartsWith('.') && uri.UserInfo.Length == 0;
        return isWeb && hostOk ? uri : null;
    }

    /// <summary>Drops trailing sentence punctuation, and closing parentheses that have no opener inside the address.</summary>
    private static string TrimTrailing(string url)
    {
        var balance = 0;
        foreach (var c in url)
        {
            balance += c == '(' ? 1 : c == ')' ? -1 : 0;
        }

        var end = url.Length;
        while (end > 0)
        {
            var last = url[end - 1];
            if (TRAILING_PUNCTUATION.Contains(last, StringComparison.Ordinal))
            {
                end--;
            }
            else if (last == ')' && balance < 0)
            {
                end--;
                balance++;
            }
            else
            {
                break;
            }
        }

        return url[..end];
    }
}
