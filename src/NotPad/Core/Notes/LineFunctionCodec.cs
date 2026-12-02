using System.Globalization;
using System.Text;

namespace NotPad.Core.Notes;

/// <summary>The stored form of a note's line functions: sparse <c>index:code:hash</c> entries joined by <c>;</c>.</summary>
/// <remarks>
/// <para>
/// <b>The letter codes are persisted; never change one.</b> <c>t</c> To do, <c>p</c> In progress, <c>r</c> In for
/// review, <c>d</c> Done, <c>c</c> Comment. <c>index</c> is the zero-based line, <c>hash</c> eight lowercase hex digits of
/// 32-bit FNV-1a over the line's UTF-16 code units, or <c>-</c> for a blank line. Example: <c>0:t:9f3a01bc;4:d:-</c>.
/// </para>
/// <para>
/// The hash is what lets a reader trust the value after a writer that knows nothing about functions (an older build,
/// an external tool) changed the text: an entry whose line no longer hashes the same is moved to the nearest line that
/// does, or dropped. Blank entries are never moved, since blank lines are interchangeable. A per-line hash was chosen over
/// one hash of the whole body so that one edited line costs only its own function.
/// </para>
/// <para>
/// Reading never throws: malformed, unknown-code and duplicate-index entries are skipped. Nothing here logs; the value
/// is derived from note text.
/// </para>
/// <para>
/// Among identical lines, entries that still match in place keep their line, and the rest go to the nearest free copy.
/// When a writer that knows nothing about functions inserts a line above several identical lines, two of them can
/// swap functions. Identical lines are interchangeable as text, so this is accepted rather than paying for an
/// order-preserving match on every read. Open tabs repair by diff instead (<see cref="LineFunctionRemap"/>).
/// </para>
/// </remarks>
internal static class LineFunctionCodec
{
    /// <summary>At most this many missed entries are moved per read; the rest are dropped, which bounds a crafted value.</summary>
    internal const int MAX_RELOCATED_ENTRIES = 100_000;

    private const char ENTRY_SEPARATOR = ';';
    private const char FIELD_SEPARATOR = ':';
    private const string BLANK_HASH = "-";
    private const int HASH_LENGTH = 8;
    private const uint FNV_OFFSET_BASIS = 2166136261;
    private const uint FNV_PRIME = 16777619;

    private const char TODO_CODE = 't';
    private const char IN_PROGRESS_CODE = 'p';
    private const char IN_REVIEW_CODE = 'r';
    private const char DONE_CODE = 'd';
    private const char COMMENT_CODE = 'c';
    private const char NOTE_CODE = 'n';

    /// <summary>The stored form of the non-None functions, or null when there are none.</summary>
    public static string? Encode(IReadOnlyList<string> lines, IReadOnlyList<LineFunction> functions)
    {
        StringBuilder? builder = null;
        var count = Math.Min(lines.Count, functions.Count);
        for (var i = 0; i < count; i++)
        {
            var code = CodeOf(functions[i]);
            if (code == null)
            {
                continue;
            }

            if (builder == null)
            {
                builder = new StringBuilder();
            }
            else
            {
                builder.Append(ENTRY_SEPARATOR);
            }

            builder.Append(CultureInfo.InvariantCulture, $"{i}")
                .Append(FIELD_SEPARATOR)
                .Append(code.Value)
                .Append(FIELD_SEPARATOR);
            if (HashValueOf(lines[i]) is { } hash)
            {
                builder.Append(CultureInfo.InvariantCulture, $"{hash:x8}");
            }
            else
            {
                builder.Append(BLANK_HASH);
            }
        }

        return builder?.ToString();
    }

    /// <summary>Functions aligned to <paramref name="lines"/>, or null when nothing survives.</summary>
    /// <param name="exact">
    /// False when any entry was skipped, moved to another line or dropped: the stored value no longer describes the text
    /// exactly and is worth writing again. True for null or empty input.
    /// </param>
    public static LineFunction[]? Decode(string? encoded, IReadOnlyList<string> lines, out bool exact) =>
        DecodeCore(encoded, lines, strict: false, relocated: null, out exact);

    /// <summary>As <see cref="Decode(string?, IReadOnlyList{string}, out bool)"/>, also saying which lines got a moved entry.</summary>
    /// <param name="relocated">True for each line whose function was moved there from another index; null when none was.</param>
    public static LineFunction[]? Decode(string? encoded, IReadOnlyList<string> lines, out bool exact, out bool[]? relocated)
    {
        var moved = new bool[lines.Count];
        var result = DecodeCore(encoded, lines, strict: false, moved, out exact);
        relocated = Array.IndexOf(moved, true) >= 0 ? moved : null;
        return result;
    }

    /// <summary>
    /// Decodes only a value that describes <paramref name="lines"/> exactly: false at the first malformed, duplicate or
    /// missed entry, with no relocation work. For input any process can forge (the clipboard).
    /// </summary>
    /// <param name="functions">Aligned to <paramref name="lines"/>, or null when the value is empty.</param>
    public static bool TryDecodeExact(string? encoded, IReadOnlyList<string> lines, out LineFunction[]? functions)
    {
        functions = DecodeCore(encoded, lines, strict: true, relocated: null, out var exact);
        return exact;
    }

    /// <summary>Splits text into lines exactly as InMemoryDocument does (\r\n, \r, \n; "" is one empty line).</summary>
    public static string[] SplitLines(string content) =>
        content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    /// <summary>
    /// Decodes against the old text, carries the functions over by line text (<see cref="LineFunctionRemap"/>) and
    /// encodes against the new text. Null in, null out, with no work.
    /// </summary>
    public static string? Remap(string oldContent, string? oldEncoded, string newContent)
    {
        if (string.IsNullOrEmpty(oldEncoded))
        {
            return null;
        }

        var oldLines = SplitLines(oldContent);
        var oldFunctions = Decode(oldEncoded, oldLines, out _);
        if (oldFunctions == null)
        {
            return null;
        }

        var newLines = SplitLines(newContent);
        return Encode(newLines, LineFunctionRemap.Map(oldLines, oldFunctions, newLines));
    }

    /// <summary>
    /// For an in-line rewrite such as a link rename: with the same line count, each line keeps its function by index and
    /// gets a fresh hash; otherwise the same as <see cref="Remap"/>.
    /// </summary>
    public static string? Reencode(string oldContent, string? oldEncoded, string newContent)
    {
        if (string.IsNullOrEmpty(oldEncoded))
        {
            return null;
        }

        var oldLines = SplitLines(oldContent);
        var newLines = SplitLines(newContent);
        if (oldLines.Length != newLines.Length)
        {
            return Remap(oldContent, oldEncoded, newContent);
        }

        var functions = Decode(oldEncoded, oldLines, out _);
        return functions == null ? null : Encode(newLines, functions);
    }

    /// <summary>True when both values decode to the same functions over <paramref name="content"/> (null = none).</summary>
    public static bool Equivalent(string content, string? a, string? b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
        {
            return true;
        }

        var lines = SplitLines(content);
        var left = Decode(a, lines, out _);
        var right = Decode(b, lines, out _);
        if (left == null || right == null)
        {
            return left == right;
        }

        return left.AsSpan().SequenceEqual(right);
    }

    /// <summary>The per-line check value: eight hex digits of FNV-1a 32, or "-" for a blank line.</summary>
    internal static string HashOf(string line) =>
        HashValueOf(line) is { } hash ? hash.ToString("x8", CultureInfo.InvariantCulture) : BLANK_HASH;

    /// <summary>FNV-1a 32 over the line's UTF-16 code units, or null for a blank line.</summary>
    private static uint? HashValueOf(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var hash = FNV_OFFSET_BASIS;
        foreach (var ch in line)
        {
            hash = unchecked((hash ^ ch) * FNV_PRIME);
        }

        return hash;
    }

    /// <param name="strict">Stop at the first entry that does not match in place, returning null with <paramref name="exact"/> false.</param>
    /// <param name="relocated">When given, set for each line that received a moved entry.</param>
    private static LineFunction[]? DecodeCore(
        string? encoded, IReadOnlyList<string> lines, bool strict, bool[]? relocated, out bool exact)
    {
        exact = true;
        if (string.IsNullOrEmpty(encoded))
        {
            return null;
        }

        var result = new LineFunction[lines.Count];
        var assigned = new bool[lines.Count];
        var seen = new bool[lines.Count];
        List<(int Index, LineFunction Function, uint Hash)>? misses = null;
        var any = false;

        var remaining = encoded.AsSpan();
        while (true)
        {
            var end = remaining.IndexOf(ENTRY_SEPARATOR);
            var entry = end < 0 ? remaining : remaining[..end];
            if (!TryParseEntry(entry, out var index, out var function, out var hash) || (index < lines.Count && seen[index]))
            {
                exact = false;
            }
            else if (index < lines.Count && HashValueOf(lines[index]) == hash)
            {
                seen[index] = true;
                result[index] = function;
                assigned[index] = true;
                any = true;
            }
            else
            {
                exact = false;
                if (index < lines.Count)
                {
                    seen[index] = true;
                }

                if (!strict && hash is { } value)
                {
                    misses ??= [];
                    misses.Add((index, function, value));
                }
            }

            if (strict && !exact)
            {
                return null;
            }

            if (end < 0)
            {
                break;
            }

            remaining = remaining[(end + 1)..];
        }

        if (misses != null)
        {
            any |= Relocate(misses, lines, result, assigned, relocated);
        }

        return any ? result : null;
    }

    private static char? CodeOf(LineFunction function) => function switch
    {
        LineFunction.ToDo => TODO_CODE,
        LineFunction.InProgress => IN_PROGRESS_CODE,
        LineFunction.InReview => IN_REVIEW_CODE,
        LineFunction.Done => DONE_CODE,
        LineFunction.Comment => COMMENT_CODE,
        LineFunction.Note => NOTE_CODE,
        _ => null
    };

    private static LineFunction FunctionOf(char code) => code switch
    {
        TODO_CODE => LineFunction.ToDo,
        IN_PROGRESS_CODE => LineFunction.InProgress,
        IN_REVIEW_CODE => LineFunction.InReview,
        DONE_CODE => LineFunction.Done,
        COMMENT_CODE => LineFunction.Comment,
        NOTE_CODE => LineFunction.Note,
        _ => LineFunction.None
    };

    /// <param name="hash">The parsed check value, or null for a blank-line entry.</param>
    private static bool TryParseEntry(ReadOnlySpan<char> entry, out int index, out LineFunction function, out uint? hash)
    {
        index = 0;
        function = LineFunction.None;
        hash = null;

        var first = entry.IndexOf(FIELD_SEPARATOR);
        if (first <= 0 || entry.Length < first + 3 || entry[first + 2] != FIELD_SEPARATOR)
        {
            return false;
        }

        var hashSpan = entry[(first + 3)..];
        if (!int.TryParse(entry[..first], NumberStyles.None, CultureInfo.InvariantCulture, out index) || !IsHash(hashSpan))
        {
            return false;
        }

        function = FunctionOf(entry[first + 1]);
        if (function == LineFunction.None)
        {
            return false;
        }

        if (!hashSpan.SequenceEqual(BLANK_HASH))
        {
            hash = uint.Parse(hashSpan, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        }

        return true;
    }

    private static bool IsHash(ReadOnlySpan<char> value)
    {
        if (value.SequenceEqual(BLANK_HASH))
        {
            return true;
        }

        if (value.Length != HASH_LENGTH)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiHexDigitLower(ch) && !char.IsAsciiDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Moves each missed non-blank entry to the nearest unassigned line with its hash; true when any landed. Near-linear
    /// (<see cref="NearestUnclaimed"/>), and at most <see cref="MAX_RELOCATED_ENTRIES"/> entries are moved.
    /// </summary>
    private static bool Relocate(
        List<(int Index, LineFunction Function, uint Hash)> misses,
        IReadOnlyList<string> lines,
        LineFunction[] result,
        bool[] assigned,
        bool[]? relocated)
    {
        Dictionary<uint, List<int>> byHash = [];
        for (var i = 0; i < lines.Count; i++)
        {
            if (HashValueOf(lines[i]) is not { } hash)
            {
                continue;
            }

            if (!byHash.TryGetValue(hash, out var indexes))
            {
                indexes = [];
                byHash[hash] = indexes;
            }

            indexes.Add(i);
        }

        var any = false;
        Dictionary<uint, NearestUnclaimed> pickers = [];
        var count = Math.Min(misses.Count, MAX_RELOCATED_ENTRIES);
        for (var m = 0; m < count; m++)
        {
            var (index, function, hash) = misses[m];
            if (!byHash.TryGetValue(hash, out var candidates))
            {
                continue;
            }

            if (!pickers.TryGetValue(hash, out var picker))
            {
                picker = new NearestUnclaimed(candidates);
                pickers[hash] = picker;
            }

            var best = picker.Claim(index, assigned);
            if (best >= 0)
            {
                result[best] = function;
                any = true;
                if (relocated != null)
                {
                    relocated[best] = true;
                }
            }
        }

        return any;
    }
}
