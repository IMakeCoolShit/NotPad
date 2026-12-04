using System.Globalization;
using System.Text;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;

namespace NotPad.Views.Controls;

/// <summary>
/// Whole-line editor commands (move, duplicate, delete, join, sort, trim, comment toggle, link rename) over an
/// <see cref="IEditorDocument"/>. Each is one undoable <see cref="IEditorDocument.ReplaceLines"/> and knows nothing
/// of the editor control, so it is testable without a window.
/// </summary>
/// <remarks>
/// Commands rearrange line strings only; the newline written back is the document's own. Move, duplicate, sort and
/// remove-duplicates carry each line's function along; the others rely on the document's line-for-line default.
/// </remarks>
internal static class LineOps
{
    /// <summary>Moves the block of lines one line up or down. Returns where the block now sits.</summary>
    public static (long StartLine, long EndLine) MoveLines(IEditorDocument doc, long startLine, long endLine, bool up)
    {
        var count = (int)(endLine - startLine + 1);

        if (up)
        {
            if (startLine == 0)
            {
                return (startLine, endLine);
            }

            var lines = new List<string>(count + 1);
            var functions = new List<LineFunction>(count + 1);
            for (var i = 0; i < count; i++)
            {
                lines.Add(doc.GetLine(startLine + i));
                functions.Add(FunctionOf(doc, startLine + i));
            }

            lines.Add(doc.GetLine(startLine - 1));
            functions.Add(FunctionOf(doc, startLine - 1));
            Replace(doc, startLine - 1, count + 1, lines, functions);
            return (startLine - 1, endLine - 1);
        }

        if (endLine >= doc.LineCount - 1)
        {
            return (startLine, endLine);
        }

        List<string> moved = new(count + 1) { doc.GetLine(endLine + 1) };
        List<LineFunction> movedFunctions = new(count + 1) { FunctionOf(doc, endLine + 1) };
        for (var i = 0; i < count; i++)
        {
            moved.Add(doc.GetLine(startLine + i));
            movedFunctions.Add(FunctionOf(doc, startLine + i));
        }

        Replace(doc, startLine, count + 1, moved, movedFunctions);
        return (startLine + 1, endLine + 1);
    }

    /// <summary>Copies the block directly below itself. Returns the copy's line range.</summary>
    public static (long StartLine, long EndLine) DuplicateLines(IEditorDocument doc, long startLine, long endLine)
    {
        var count = (int)(endLine - startLine + 1);
        var block = new List<string>(count * 2);
        var functions = new List<LineFunction>(count * 2);
        for (var i = 0; i < count; i++)
        {
            block.Add(doc.GetLine(startLine + i));
            functions.Add(FunctionOf(doc, startLine + i));
        }

        block.AddRange(block.GetRange(0, count));
        functions.AddRange(functions.GetRange(0, count));
        Replace(doc, startLine, count, block, functions);
        return (endLine + 1, endLine + count);
    }

    /// <summary>Removes the block. Returns the line the caret should land on.</summary>
    public static long DeleteLines(IEditorDocument doc, long startLine, long endLine)
    {
        var count = (int)(endLine - startLine + 1);
        doc.ReplaceLines(startLine, count, []);
        return Math.Clamp(startLine, 0, Math.Max(0, doc.LineCount - 1));
    }

    /// <summary>Joins the lines in the range (or the line with the next) with a single space, blank-aware.</summary>
    public static void JoinLines(IEditorDocument doc, long startLine, long endLine)
    {
        if (endLine == startLine)
        {
            if (startLine + 1 >= doc.LineCount)
            {
                return;
            }

            endLine = startLine + 1;
        }

        var count = (int)(endLine - startLine + 1);
        var texts = new string[count];
        for (var i = 0; i < count; i++)
        {
            texts[i] = doc.GetLine(startLine + i);
        }

        // First line keeps its leading whitespace, drops its trailing; the last keeps its trailing,
        // drops its leading; middle lines are trimmed both ends. Glue is a space unless either side
        // is blank.
        var builder = new StringBuilder(texts[0].TrimEnd());
        for (var i = 1; i < count; i++)
        {
            var lower = i < count - 1 ? texts[i].Trim() : texts[i].TrimStart();
            var glue = texts[i - 1].Trim().Length == 0 || texts[i].Trim().Length == 0 ? string.Empty : " ";
            builder.Append(glue).Append(lower);
        }

        doc.ReplaceLines(startLine, count, [builder.ToString()]);
    }

    /// <summary>
    /// Sorts the lines in the range alphabetically, case-insensitively then by ordinal. A single line
    /// means the whole document, because sorting one line is nothing and the user meant something.
    /// </summary>
    public static void SortLines(IEditorDocument doc, long startLine, long endLine)
    {
        if (endLine - startLine + 1 < 2)
        {
            startLine = 0;
            endLine = Math.Max(0, doc.LineCount - 1);
        }

        var count = (int)(endLine - startLine + 1);
        if (count < 2)
        {
            return;
        }

        var texts = new List<string>(count);
        var rows = new List<(string Text, LineFunction Function)>(count);
        for (var i = 0; i < count; i++)
        {
            var text = doc.GetLine(startLine + i);
            texts.Add(text);
            rows.Add((text, FunctionOf(doc, startLine + i)));
        }

        // OrderBy is stable, so equal lines keep their order and their functions.
        var sorted = rows
            .OrderBy(row => row.Text, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Text, StringComparer.Ordinal)
            .ToList();

        var sortedTexts = sorted.ConvertAll(row => row.Text);
        if (!sortedTexts.SequenceEqual(texts, StringComparer.Ordinal))
        {
            Replace(doc, startLine, count, sortedTexts, sorted.ConvertAll(row => row.Function));
        }
    }

    /// <summary>
    /// Keeps the first occurrence of each line in the range and drops later exact repeats, as one
    /// undoable step. A single line means the whole document, as for <see cref="SortLines"/>.
    /// </summary>
    public static int RemoveDuplicateLines(IEditorDocument doc, long startLine, long endLine)
    {
        if (endLine - startLine + 1 < 2)
        {
            startLine = 0;
            endLine = Math.Max(0, doc.LineCount - 1);
        }

        var count = (int)(endLine - startLine + 1);
        if (count < 2)
        {
            return 0;
        }

        // The kept line takes its first occurrence's function, else the first function among its removed repeats.
        Dictionary<string, int> keptIndex = new(StringComparer.Ordinal);
        List<string> kept = new(count);
        List<LineFunction> keptFunctions = new(count);
        for (var i = 0; i < count; i++)
        {
            var text = doc.GetLine(startLine + i);
            var function = FunctionOf(doc, startLine + i);
            if (keptIndex.TryGetValue(text, out var index))
            {
                if (keptFunctions[index] == LineFunction.None)
                {
                    keptFunctions[index] = function;
                }

                continue;
            }

            keptIndex[text] = kept.Count;
            kept.Add(text);
            keptFunctions.Add(function);
        }

        var removed = count - kept.Count;
        if (removed > 0)
        {
            Replace(doc, startLine, count, kept, keptFunctions);
        }

        return removed;
    }

    /// <summary>Removes spaces and tabs from the end of every line, as one undoable step.</summary>
    public static int TrimTrailingWhitespace(IEditorDocument doc)
    {
        long first = -1;
        long last = -1;
        var changed = 0;
        for (long i = 0; i < doc.LineCount; i++)
        {
            var text = doc.GetLine(i);
            if (text.TrimEnd(' ', '\t').Length != text.Length)
            {
                if (first < 0)
                {
                    first = i;
                }

                last = i;
                changed++;
            }
        }

        if (first < 0)
        {
            return 0;
        }

        var count = (int)(last - first + 1);
        var lines = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            lines.Add(doc.GetLine(first + i).TrimEnd(' ', '\t'));
        }

        doc.ReplaceLines(first, count, lines);
        return changed;
    }

    /// <summary>
    /// Adds <paramref name="prefix"/> after the indentation of every non-blank line in the range, or
    /// removes it from every line when they all already carry it. Blank lines are left alone.
    /// </summary>
    public static void ToggleLinePrefix(IEditorDocument doc, long startLine, long endLine, string prefix)
    {
        var count = (int)(endLine - startLine + 1);
        var bare = prefix.TrimEnd();

        var anyNonBlank = false;
        var allHave = true;
        for (var i = 0; i < count; i++)
        {
            var text = doc.GetLine(startLine + i);
            if (text.Trim().Length == 0)
            {
                continue;
            }

            anyNonBlank = true;
            if (!text.TrimStart().StartsWith(bare, StringComparison.Ordinal))
            {
                allHave = false;
            }
        }

        if (!anyNonBlank)
        {
            return;
        }

        var lines = new List<string>(count);
        var memory = WithFormats(doc);
        var formats = memory == null ? null : new List<LineFormat?>(count);
        for (var i = 0; i < count; i++)
        {
            var text = doc.GetLine(startLine + i);
            var indent = LeadingWhitespace(text);
            var remove = 0;
            var insert = string.Empty;

            if (allHave)
            {
                var body = text[indent.Length..];
                if (body.StartsWith(bare, StringComparison.Ordinal))
                {
                    remove = bare.Length;
                    if (body.Length > remove && body[remove] == ' ' && prefix.Length > bare.Length)
                    {
                        remove++;
                    }
                }
            }
            else if (text.Trim().Length > 0)
            {
                insert = prefix;
            }

            lines.Add(indent + insert + text[(indent.Length + remove)..]);
            formats?.Add(LineFormats.ReplaceSpans(memory!.GetFormat(startLine + i), text.Length, [(indent.Length, remove, insert.Length)]));
        }

        ReplaceWithFormats(doc, startLine, count, lines, formats);
    }

    /// <summary>
    /// Renames every link to <paramref name="oldName"/>, read as the editor reads one (<see cref="AttachmentLink.ParseLink"/>),
    /// to <paramref name="newName"/>, keeping a <c>@ 01:42</c> moment after the name. Returns how many changed.
    /// </summary>
    public static int RenameLinks(IEditorDocument doc, string oldName, string newName)
    {
        long first = -1;
        long last = -1;
        Dictionary<long, string> renamed = [];
        var memory = WithFormats(doc);
        Dictionary<long, LineFormat?> renamedFormats = [];
        List<(int Start, int Length, int NewLength)>? spans = memory == null ? null : [];
        var total = 0;
        for (long i = 0; i < doc.LineCount; i++)
        {
            var text = doc.GetLine(i);
            spans?.Clear();
            var replaced = RenameLinksInLine(text, oldName, newName, ref total, spans);
            if (!ReferenceEquals(replaced, text))
            {
                if (first < 0)
                {
                    first = i;
                }

                last = i;
                renamed[i] = replaced;
                if (spans != null)
                {
                    renamedFormats[i] = LineFormats.ReplaceSpans(memory!.GetFormat(i), text.Length, spans);
                }
            }
        }

        if (first < 0)
        {
            return 0;
        }

        var count = (int)(last - first + 1);
        var lines = new List<string>(count);
        var formats = memory == null ? null : new List<LineFormat?>(count);
        for (var i = 0; i < count; i++)
        {
            lines.Add(renamed.TryGetValue(first + i, out var replaced) ? replaced : doc.GetLine(first + i));
            formats?.Add(renamedFormats.TryGetValue(first + i, out var format) ? format : memory!.GetFormat(first + i));
        }

        ReplaceWithFormats(doc, first, count, lines, formats);
        return total;
    }

    /// <summary>
    /// <paramref name="text"/> with its links to <paramref name="oldName"/> renamed; the same instance when it has none.
    /// Each rename is added to <paramref name="spans"/> when given.
    /// </summary>
    private static string RenameLinksInLine(
        string text, string oldName, string newName, ref int total, List<(int Start, int Length, int NewLength)>? spans)
    {
        StringBuilder? builder = null;
        var copied = 0;
        foreach (var (start, _, inner) in AttachmentLink.Scan(text))
        {
            if (!string.Equals(AttachmentLink.ParseLink(inner).Name, oldName, StringComparison.Ordinal))
            {
                continue;
            }

            // The parsed name is the inner text past any leading spaces; whatever follows it stays.
            var nameStart = start + 1 + inner.IndexOf(oldName, StringComparison.Ordinal);
            builder ??= new StringBuilder(text.Length);
            builder.Append(text, copied, nameStart - copied).Append(newName);
            spans?.Add((nameStart, oldName.Length, newName.Length));
            copied = nameStart + oldName.Length;
            total++;
        }

        return builder == null ? text : builder.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>What the change-case command should produce.</summary>
    internal enum CaseMode
    {
        Upper,
        Lower,
        Title
    }

    /// <summary>Rewrites text in the given case using the current culture.</summary>
    public static string ChangeCase(string text, CaseMode mode)
    {
        var culture = CultureInfo.CurrentCulture;
        return mode switch
        {
            CaseMode.Upper => text.ToUpper(culture),
            CaseMode.Lower => text.ToLower(culture),
            _ => culture.TextInfo.ToTitleCase(text.ToLower(culture))
        };
    }

    /// <summary>The word under or immediately before <paramref name="column"/> in a line's text.</summary>
    public static (int Start, int Length) WordAt(string lineText, int column)
    {
        column = Math.Clamp(column, 0, lineText.Length);
        var start = column;
        var end = column;
        while (start > 0 && IsWordChar(lineText[start - 1]))
        {
            start--;
        }

        while (end < lineText.Length && IsWordChar(lineText[end]))
        {
            end++;
        }

        return (start, end - start);
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_' || c == '\'';

    private static LineFunction FunctionOf(IEditorDocument doc, long line) =>
        doc is InMemoryDocument memory ? memory.GetFunction(line) : LineFunction.None;

    /// <summary>The note behind <paramref name="doc"/> when it has fonts that an in-line edit must carry, else null.</summary>
    internal static InMemoryDocument? WithFormats(IEditorDocument doc) => doc is InMemoryDocument { HasFormats: true } memory ? memory : null;

    /// <summary>One undoable replace that carries <paramref name="formats"/> into the note, or a plain one when they are null.</summary>
    internal static void ReplaceWithFormats(
        IEditorDocument doc, long startLine, int count, IReadOnlyList<string> lines, IReadOnlyList<LineFormat?>? formats)
    {
        if (formats != null && doc is InMemoryDocument memory)
        {
            memory.ReplaceLines(startLine, count, lines, formats);
        }
        else
        {
            doc.ReplaceLines(startLine, count, lines);
        }
    }

    /// <summary>One undoable replace that carries <paramref name="functions"/> where the document keeps them.</summary>
    private static void Replace(
        IEditorDocument doc, long startLine, long count, IReadOnlyList<string> lines, IReadOnlyList<LineFunction> functions)
    {
        if (doc is InMemoryDocument memory)
        {
            memory.ReplaceLines(startLine, count, lines, functions);
        }
        else
        {
            doc.ReplaceLines(startLine, count, lines);
        }
    }

    private static string LeadingWhitespace(string text)
    {
        var count = 0;
        while (count < text.Length && (text[count] == ' ' || text[count] == '\t'))
        {
            count++;
        }

        return text[..count];
    }
}
