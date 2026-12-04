using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace NotPad.Core.Notes;

/// <summary>A font override: a family and/or a size. A null part inherits (from the line's font, then the editor's).</summary>
/// <param name="Family">The font family; empty is the editor's own font, set explicitly (to undo a line font on a word).</param>
/// <param name="Size">The size in points at the default zoom (<see cref="AppConstants.DEFAULT_EDITOR_FONT_SIZE"/> is the editor's own).</param>
internal readonly record struct FontSpec(string? Family, double? Size)
{
    public bool IsEmpty => Family == null && Size == null;

    /// <summary>This font's parts, with <paramref name="under"/> filling the ones it leaves open.</summary>
    public FontSpec Over(FontSpec under) => new(Family ?? under.Family, Size ?? under.Size);

    /// <summary>This font with the parts <paramref name="font"/> sets taken out (they move to the line).</summary>
    public FontSpec Without(FontSpec font) => new(font.Family != null ? null : Family, font.Size != null ? null : Size);
}

/// <summary>A font over the characters <c>[Start, End)</c> of one line.</summary>
internal readonly record struct FontRun(int Start, int End, FontSpec Font);

/// <summary>
/// The fonts of one line: a font for the whole line (what new text on it gets, empty lines included) and runs over parts
/// of it that override the line's. Immutable; every change makes a new one, so the undo stack can hold the old.
/// </summary>
internal sealed class LineFormat(FontSpec line, FontRun[]? runs)
{
    public FontSpec Line { get; } = line;

    /// <summary>Sorted, non-overlapping, never empty, never touching an equal neighbour.</summary>
    public FontRun[] Runs { get; } = runs ?? [];

    /// <summary>The font of the character at <paramref name="column"/>: its run's over the line's.</summary>
    public FontSpec At(int column)
    {
        foreach (var run in Runs)
        {
            if (column < run.Start)
            {
                break;
            }

            if (column < run.End)
            {
                return run.Font.Over(Line);
            }
        }

        return Line;
    }

    public static bool Same(LineFormat? a, LineFormat? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a == null || b == null || a.Line != b.Line || a.Runs.Length != b.Runs.Length)
        {
            return false;
        }

        for (var i = 0; i < a.Runs.Length; i++)
        {
            if (a.Runs[i] != b.Runs[i])
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// How fonts follow edits, and how they are stored. Typing continues the font of the character before the caret (at the
/// start of a line, the one after it), Enter carries the line's font to the new line, and deleted text takes its fonts
/// with it.
/// </summary>
internal static class LineFormats
{
    /// <summary>At most this many stored entries are read, which bounds a crafted value.</summary>
    internal const int MAX_ENTRIES = 200_000;

    /// <summary>How far a stored entry whose line changed looks for its line's text before it is dropped.</summary>
    private const int RELOCATE_WINDOW = 200;

    private const uint FNV_OFFSET_BASIS = 2166136261;
    private const uint FNV_PRIME = 16777619;
    private const string BLANK_HASH = "-";

    /// <summary>Clips, sorts and merges the runs for a line of <paramref name="length"/> characters; null when nothing is left.</summary>
    public static LineFormat? Normalize(FontSpec line, IEnumerable<FontRun> runs, int length)
    {
        // The editor's own font said explicitly only matters under a line font; anywhere else it is no font at all.
        line = Plain(line, default);
        List<FontRun>? kept = null;
        foreach (var source in runs.OrderBy(run => run.Start))
        {
            var run = source with { Font = Plain(source.Font, line) };
            var start = Math.Max(0, run.Start);
            var end = Math.Min(length, run.End);
            if (end <= start || run.Font.IsEmpty)
            {
                continue;
            }

            kept ??= [];
            if (kept.Count > 0 && kept[^1].End >= start && kept[^1].Font == run.Font)
            {
                kept[^1] = kept[^1] with { End = Math.Max(kept[^1].End, end) };
                continue;
            }

            if (kept.Count > 0 && kept[^1].End > start)
            {
                start = kept[^1].End;   // overlaps never happen from these ops; a crafted value is cut, not trusted
                if (end <= start)
                {
                    continue;
                }
            }

            kept.Add(new FontRun(start, end, run.Font));
        }

        return line.IsEmpty && kept == null ? null : new LineFormat(line, kept?.ToArray());
    }

    /// <summary><paramref name="font"/> without the parts that only restate the editor's own font where <paramref name="under"/> sets nothing.</summary>
    private static FontSpec Plain(FontSpec font, FontSpec under) => new(
        font.Family is "" && under.Family == null ? null : font.Family,
        font.Size is { } size && under.Size == null && Math.Abs(size - AppConstants.DEFAULT_EDITOR_FONT_SIZE) < 0.01 ? null : font.Size);

    /// <summary>The run font that text typed at <paramref name="column"/> continues, or null for the line's own.</summary>
    public static FontSpec? Inherit(LineFormat? format, int column)
    {
        if (format == null)
        {
            return null;
        }

        foreach (var run in format.Runs)
        {
            if ((run.Start < column && column <= run.End) || (column == 0 && run.Start == 0))
            {
                return run.Font;
            }
        }

        return null;
    }

    /// <summary>
    /// The fonts of the lines that replace <c>(startColumn of first)..(endColumn of last)</c> with <paramref name="segments"/>
    /// (one per resulting line, the first joined to the text before the range, the last to the text after it). Null when
    /// neither end line has a font.
    /// </summary>
    public static LineFormat?[]? Replace(
        LineFormat? first,
        LineFormat? last,
        int startColumn,
        int endColumn,
        int lastLength,
        IReadOnlyList<string> segments)
    {
        if (first == null && last == null)
        {
            return null;
        }

        var inherit = Inherit(first, startColumn);
        var prefix = Clip(first, 0, startColumn, 0);
        var suffix = Clip(last, endColumn, lastLength, -endColumn);
        var result = new LineFormat?[segments.Count];
        var lineFont = first?.Line ?? default;

        if (segments.Count == 1)
        {
            var insertedEnd = startColumn + segments[0].Length;
            var runs = new List<FontRun>(prefix);
            if (inherit is { } font)
            {
                runs.Add(new FontRun(startColumn, insertedEnd, font));
            }

            runs.AddRange(suffix.Select(run => run with { Start = run.Start + insertedEnd, End = run.End + insertedEnd }));
            result[0] = Normalize(lineFont, runs, insertedEnd + (lastLength - endColumn));
            return result;
        }

        for (var i = 0; i < segments.Count; i++)
        {
            var runs = new List<FontRun>();
            var from = i == 0 ? startColumn : 0;
            var segmentEnd = from + segments[i].Length;
            if (i == 0)
            {
                runs.AddRange(prefix);
            }

            if (inherit is { } font)
            {
                runs.Add(new FontRun(from, segmentEnd, font));
            }

            var length = segmentEnd;
            var line = lineFont;
            if (i == segments.Count - 1)
            {
                runs.AddRange(suffix.Select(run => run with { Start = run.Start + segmentEnd, End = run.End + segmentEnd }));
                length += lastLength - endColumn;
                line = last?.Line ?? lineFont;
            }

            result[i] = Normalize(line, runs, length);
        }

        return result;
    }

    /// <summary>
    /// The format of a line after in-line replacements: each of <paramref name="spans"/> (in order, not overlapping) put
    /// <c>NewLength</c> characters in place of its <c>Length</c> at <c>Start</c>. Untouched text keeps its fonts, moved
    /// along; new text continues the font before it, as typing does.
    /// </summary>
    public static LineFormat? ReplaceSpans(LineFormat? format, int length, IReadOnlyList<(int Start, int Length, int NewLength)> spans)
    {
        if (format == null)
        {
            return null;
        }

        var runs = new List<FontRun>();
        var copied = 0;
        var shift = 0;
        foreach (var (start, removed, inserted) in spans)
        {
            runs.AddRange(Clip(format, copied, start, shift));
            if (Inherit(format, start) is { } font)
            {
                runs.Add(new FontRun(start + shift, start + shift + inserted, font));
            }

            shift += inserted - removed;
            copied = start + removed;
        }

        runs.AddRange(Clip(format, copied, length, shift));
        return Normalize(format.Line, runs, length + shift);
    }

    /// <summary>The format after <paramref name="count"/> characters were put in front of the line (an indent).</summary>
    public static LineFormat? Indent(LineFormat? format, int count, int newLength) => format == null
        ? null
        : Normalize(format.Line, format.Runs.Select(run => run with { Start = run.Start + count, End = run.End + count }), newLength);

    /// <summary>The format after the first <paramref name="removed"/> characters of the line were taken off.</summary>
    public static LineFormat? Outdent(LineFormat? format, int removed, int newLength) => format == null
        ? null
        : Normalize(format.Line, Clip(format, removed, int.MaxValue, -removed), newLength);

    /// <summary>The format with <paramref name="font"/> laid over <c>[from, to)</c>; its unset parts keep what was there.</summary>
    public static LineFormat? ApplyRange(LineFormat? format, int from, int to, FontSpec font, int length)
    {
        var line = format?.Line ?? default;
        var runs = new List<FontRun>();
        runs.AddRange(Clip(format, 0, from, 0));
        runs.AddRange(Clip(format, to, length, 0));

        // Inside the range: every stretch gets the new font over whatever run (or none) it had.
        var at = from;
        foreach (var run in format?.Runs ?? [])
        {
            if (run.End <= from || run.Start >= to)
            {
                continue;
            }

            var start = Math.Max(run.Start, from);
            if (start > at)
            {
                runs.Add(new FontRun(at, start, font));
            }

            var end = Math.Min(run.End, to);
            runs.Add(new FontRun(start, end, font.Over(run.Font)));
            at = end;
        }

        if (at < to)
        {
            runs.Add(new FontRun(at, to, font));
        }

        return Normalize(line, runs, length);
    }

    /// <summary>The format with <paramref name="font"/> set for the whole line; runs lose the parts it sets.</summary>
    public static LineFormat? ApplyLine(LineFormat? format, FontSpec font, int length) =>
        Normalize(font.Over(format?.Line ?? default), (format?.Runs ?? []).Select(run => run with { Font = run.Font.Without(font) }), length);

    /// <summary>The format with no font over <c>[from, to)</c>: the editor's own there, even under a line font.</summary>
    public static LineFormat? ClearRange(LineFormat? format, int from, int to, int length)
    {
        if (format == null)
        {
            return null;
        }

        var runs = new List<FontRun>(Clip(format, 0, from, 0));
        runs.AddRange(Clip(format, to, length, 0));
        if (!format.Line.IsEmpty)
        {
            // Under a line font, "no font" has to be said: the editor's family and size, explicitly.
            runs.Add(new FontRun(from, to, new FontSpec(format.Line.Family != null ? string.Empty : null,
                format.Line.Size != null ? AppConstants.DEFAULT_EDITOR_FONT_SIZE : null)));
        }

        return Normalize(format.Line, runs, length);
    }

    /// <summary>The runs of <paramref name="format"/> cut to <c>[from, to)</c> and moved by <paramref name="shift"/>.</summary>
    private static List<FontRun> Clip(LineFormat? format, int from, int to, int shift)
    {
        var runs = new List<FontRun>();
        if (format == null)
        {
            return runs;
        }

        foreach (var run in format.Runs)
        {
            var start = Math.Max(run.Start, from);
            var end = Math.Min(run.End, to);
            if (end > start)
            {
                runs.Add(new FontRun(start + shift, end + shift, run.Font));
            }
        }

        return runs;
    }

    /// <summary>
    /// The stored form: a JSON array of <c>{i, h, f?, s?, r?}</c> (line index, hash of the line's text or "-" for a blank
    /// line, line family, line size, runs as <c>[start, end, family|null, size|null]</c>). Null when no line has a font.
    /// </summary>
    public static string? Encode(IReadOnlyList<string> lines, IReadOnlyList<LineFormat?> formats)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var any = false;
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            var count = Math.Min(lines.Count, formats.Count);
            for (var i = 0; i < count; i++)
            {
                if (formats[i] is not { } format)
                {
                    continue;
                }

                any = true;
                writer.WriteStartObject();
                writer.WriteNumber("i", i);
                writer.WriteString("h", HashOf(lines[i]));
                WriteFont(writer, format.Line);
                if (format.Runs.Length > 0)
                {
                    writer.WriteStartArray("r");
                    foreach (var run in format.Runs)
                    {
                        writer.WriteStartArray();
                        writer.WriteNumberValue(run.Start);
                        writer.WriteNumberValue(run.End);
                        WriteNullable(writer, run.Font.Family);
                        if (run.Font.Size is { } size)
                        {
                            writer.WriteNumberValue(size);
                        }
                        else
                        {
                            writer.WriteNullValue();
                        }

                        writer.WriteEndArray();
                    }

                    writer.WriteEndArray();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return any ? Encoding.UTF8.GetString(buffer.WrittenSpan) : null;
    }

    /// <summary>
    /// Formats aligned to <paramref name="lines"/>, or null when nothing survives. An entry whose line no longer has the
    /// text it was saved with moves to the nearest line that does, or is dropped. Never throws.
    /// </summary>
    public static LineFormat?[]? Decode(string? encoded, IReadOnlyList<string> lines)
    {
        if (string.IsNullOrEmpty(encoded) || lines.Count == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(encoded);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var result = new LineFormat?[lines.Count];
            var any = false;
            var read = 0;
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                if (++read > MAX_ENTRIES)
                {
                    break;
                }

                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("i", out var indexElement) || !indexElement.TryGetInt32(out var index)
                    || !entry.TryGetProperty("h", out var hashElement) || hashElement.GetString() is not { } hash)
                {
                    continue;
                }

                var target = Locate(lines, result, index, hash);
                if (target < 0)
                {
                    continue;
                }

                var runs = new List<FontRun>();
                if (entry.TryGetProperty("r", out var runsElement) && runsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var run in runsElement.EnumerateArray())
                    {
                        if (run.ValueKind == JsonValueKind.Array && run.GetArrayLength() == 4
                            && run[0].TryGetInt32(out var start) && run[1].TryGetInt32(out var end))
                        {
                            runs.Add(new FontRun(start, end, new FontSpec(ReadFamily(run[2]), ReadSize(run[3]))));
                        }
                    }
                }

                var line = new FontSpec(
                    entry.TryGetProperty("f", out var family) ? ReadFamily(family) : null,
                    entry.TryGetProperty("s", out var size) ? ReadSize(size) : null);
                result[target] = Normalize(line, runs, lines[target].Length);
                any |= result[target] != null;
            }

            return any ? result : null;
        }
        catch (JsonException)
        {
            return null;   // a damaged value only costs the fonts; the text is untouched
        }
    }

    /// <summary>The line the entry belongs on: its own when the text still matches, else the nearest free match, else -1.</summary>
    private static int Locate(IReadOnlyList<string> lines, LineFormat?[] taken, int index, string hash)
    {
        if (index >= 0 && index < lines.Count && taken[index] == null && HashOf(lines[index]) == hash)
        {
            return index;
        }

        if (hash == BLANK_HASH)
        {
            return -1;   // blank lines are interchangeable: never moved
        }

        for (var distance = 1; distance <= RELOCATE_WINDOW; distance++)
        {
            foreach (var candidate in new[] { index - distance, index + distance })
            {
                if (candidate >= 0 && candidate < lines.Count && taken[candidate] == null && HashOf(lines[candidate]) == hash)
                {
                    return candidate;
                }
            }
        }

        return -1;
    }

    private static void WriteFont(Utf8JsonWriter writer, FontSpec font)
    {
        if (font.Family != null)
        {
            writer.WriteString("f", font.Family);
        }

        if (font.Size is { } size)
        {
            writer.WriteNumber("s", size);
        }
    }

    private static void WriteNullable(Utf8JsonWriter writer, string? value)
    {
        if (value == null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }

    private static string? ReadFamily(JsonElement element) =>
        element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static double? ReadSize(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetDouble(out var size)
            ? Math.Clamp(size, AppConstants.MIN_EDITOR_FONT_SIZE, AppConstants.MAX_FORMAT_FONT_SIZE)
            : null;

    /// <summary>FNV-1a over the line's UTF-16 code units, as eight hex digits; "-" for a blank line.</summary>
    private static string HashOf(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return BLANK_HASH;
        }

        var hash = FNV_OFFSET_BASIS;
        foreach (var ch in line)
        {
            hash = (hash ^ ch) * FNV_PRIME;
        }

        return hash.ToString("x8", CultureInfo.InvariantCulture);
    }
}
