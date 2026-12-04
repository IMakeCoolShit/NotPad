using System.Text;

namespace NotPad.Core.Notes;

/// <summary>Copy with Functions: readable text for other apps and a private payload that NotPad pastes back with functions.</summary>
/// <remarks>
/// Copy with Functions gives other apps readable prefixes and NotPad the clean text plus a private format:
/// <c>"1\n" + encoded functions + "\n" + clean text</c>. Any process can write the clipboard, so parsing never throws,
/// refuses a payload over <see cref="MAX_PAYLOAD_CHARS"/>, and refuses one whose hashes do not match its own text.
/// </remarks>
internal static class LineFunctionClipboard
{
    internal const string PAYLOAD_VERSION = "1";

    /// <summary>
    /// The longest payload <see cref="TryParse"/> reads: twice the editor's 64M-character copy limit, room for the text
    /// and its encoded functions.
    /// </summary>
    internal const int MAX_PAYLOAD_CHARS = 2 * 64 * 1024 * 1024;

    private const char LINE_SEPARATOR = '\n';
    private const int HEADER_LINES = 2;

    private const string TODO_PREFIX = "- [ ] ";
    private const string DONE_PREFIX = "- [x] ";
    private const string IN_PROGRESS_PREFIX = "[In progress] ";
    private const string IN_REVIEW_PREFIX = "[In for review] ";
    private const string COMMENT_PREFIX = "// ";
    private const string NOTE_PREFIX = "Note: ";
    private const string OPEN_TICK_PREFIX = "[ ] ";
    private const string DONE_TICK_PREFIX = "[x] ";

    /// <summary>The fragments as plain text with a readable prefix on each line that has a function, joined with "\n".</summary>
    public static string ToReadableText(IReadOnlyList<string> fragments, IReadOnlyList<LineFunction> functions)
    {
        StringBuilder builder = new(TextLength(fragments));
        for (var i = 0; i < fragments.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(LINE_SEPARATOR);
            }

            builder.Append(PrefixOf(i < functions.Count ? functions[i] : LineFunction.None)).Append(fragments[i]);
        }

        return builder.ToString();
    }

    /// <summary>The private payload: version, encoded functions (or empty) and the clean text, one per line.</summary>
    public static string ToPayload(IReadOnlyList<string> fragments, IReadOnlyList<LineFunction> functions)
    {
        var encoded = LineFunctionCodec.Encode(fragments, functions) ?? string.Empty;
        StringBuilder builder = new(PAYLOAD_VERSION.Length + encoded.Length + 2 + TextLength(fragments));
        builder.Append(PAYLOAD_VERSION).Append(LINE_SEPARATOR).Append(encoded).Append(LINE_SEPARATOR);
        for (var i = 0; i < fragments.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(LINE_SEPARATOR);
            }

            builder.Append(fragments[i]);
        }

        return builder.ToString();
    }

    /// <summary>Clean fragments and their functions, or false for a missing, other-version or malformed payload.</summary>
    public static bool TryParse(string? payload, out string[] fragments, out LineFunction[] functions)
    {
        fragments = [];
        functions = [];
        if (string.IsNullOrEmpty(payload) || payload.Length > MAX_PAYLOAD_CHARS)
        {
            return false;
        }

        var lines = LineFunctionCodec.SplitLines(payload);
        if (lines.Length <= HEADER_LINES || !string.Equals(lines[0], PAYLOAD_VERSION, StringComparison.Ordinal))
        {
            return false;
        }

        var encoded = lines[1];
        var text = lines[HEADER_LINES..];
        if (!LineFunctionCodec.TryDecodeExact(encoded, text, out var decoded))
        {
            return false;
        }

        fragments = text;
        functions = decoded ?? new LineFunction[text.Length];
        return true;
    }

    /// <summary>The fragments' length joined with separators, capped at int range, for sizing a builder.</summary>
    private static int TextLength(IReadOnlyList<string> fragments)
    {
        long length = Math.Max(0, fragments.Count - 1);
        foreach (var fragment in fragments)
        {
            length += fragment.Length;
        }

        return (int)Math.Min(length, Array.MaxLength);
    }

    /// <summary>Plain Copy's prefix: <c>[x] </c> for Done, <c>[ ] </c> for any open todo state, "" for everything else.</summary>
    public static string TodoPrefixOf(LineFunction function) => function switch
    {
        LineFunction.Done => DONE_TICK_PREFIX,
        _ when LineFunctions.IsOpen(function) => OPEN_TICK_PREFIX,
        _ => string.Empty
    };

    /// <summary>The readable prefix for a function ("" for None).</summary>
    public static string PrefixOf(LineFunction function) => function switch
    {
        LineFunction.ToDo => TODO_PREFIX,
        LineFunction.InProgress => IN_PROGRESS_PREFIX,
        LineFunction.InReview => IN_REVIEW_PREFIX,
        LineFunction.Done => DONE_PREFIX,
        LineFunction.Comment => COMMENT_PREFIX,
        LineFunction.Note => NOTE_PREFIX,
        _ => string.Empty
    };
}
