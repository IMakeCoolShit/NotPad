using System.Diagnostics;
using System.Text.RegularExpressions;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;

namespace NotPad.Views.Controls;

/// <summary>
/// Find and replace over an <see cref="IEditorDocument"/> for the in-memory note find bar: plain text, whole
/// word or regex, per <see cref="FindOptions"/>. Matches are within a single line (the find box is one line),
/// searched line by line so a note of any in-memory size costs only what it scans. Huge files use the
/// disk-backed <c>HugeFileSearch</c> instead. Every operation has a whole-document form and a "…InRange" form
/// that restricts the work to a range of whole lines, for "search in range" and "replace in range".
/// </summary>
/// <remarks>
/// The query is validated by the caller with <see cref="FindPattern.TryCreate"/>; an invalid pattern here throws
/// <see cref="ArgumentException"/>. In pattern mode each match is bounded by the regex timeout and each whole
/// operation by <see cref="AppConstants.REGEX_TOTAL_BUDGET_MS"/>; past either it throws
/// <see cref="RegexMatchTimeoutException"/>, which the find bar shows as "Pattern too slow: stopped."
/// </remarks>
internal static class PlainTextSearch
{
    /// <summary>A found occurrence: where it starts and how long it is.</summary>
    public readonly record struct Match(long Line, int Column, int Length);

    /// <summary>The next match at or after (<paramref name="fromLine"/>, <paramref name="fromColumn"/>), wrapping.</summary>
    public static Match? FindNext(IEditorDocument doc, string query, long fromLine, int fromColumn, FindOptions options) =>
        FindNextInRange(doc, query, fromLine, fromColumn, 0, doc.LineCount - 1, options);

    /// <summary>
    /// The next match at or after the caret, restricted to lines <paramref name="startLine"/>..<paramref name="endLine"/>
    /// and wrapping within that range.
    /// </summary>
    public static Match? FindNextInRange(IEditorDocument doc, string query, long fromLine, int fromColumn, long startLine, long endLine, FindOptions options)
    {
        if (!TryPrepare(doc, query, options, ref startLine, ref endLine, out var pattern))
        {
            return null;
        }

        var budget = Budget.Start(pattern);

        // After the caret, to the end of the range.
        for (var line = Math.Max(startLine, fromLine); line <= endLine; line++)
        {
            budget.Check();
            var text = doc.GetLine(line);
            var column = line == fromLine ? fromColumn : 0;
            foreach (var hit in pattern.Matches(text, column))
            {
                return new Match(line, hit.Column, hit.Length);
            }
        }

        // Nothing after the caret: wrap to the first match in the range.
        var wrapEnd = Math.Min(fromLine, endLine);
        for (var line = startLine; line <= wrapEnd; line++)
        {
            budget.Check();
            foreach (var hit in pattern.Matches(doc.GetLine(line)))
            {
                return new Match(line, hit.Column, hit.Length);
            }
        }

        return null;
    }

    /// <summary>The previous match before (<paramref name="fromLine"/>, <paramref name="fromColumn"/>), wrapping.</summary>
    public static Match? FindPrevious(IEditorDocument doc, string query, long fromLine, int fromColumn, FindOptions options) =>
        FindPreviousInRange(doc, query, fromLine, fromColumn, 0, doc.LineCount - 1, options);

    /// <summary>The previous match (the last one starting before the caret), restricted to a line range, wrapping within it.</summary>
    public static Match? FindPreviousInRange(IEditorDocument doc, string query, long fromLine, int fromColumn, long startLine, long endLine, FindOptions options)
    {
        if (!TryPrepare(doc, query, options, ref startLine, ref endLine, out var pattern))
        {
            return null;
        }

        var budget = Budget.Start(pattern);

        // Before the caret, back to the start of the range.
        for (var line = Math.Min(endLine, fromLine); line >= startLine; line--)
        {
            budget.Check();
            var limit = line == fromLine ? fromColumn : int.MaxValue;
            if (LastMatch(pattern, doc.GetLine(line), limit) is { } hit)
            {
                return new Match(line, hit.Column, hit.Length);
            }
        }

        // Nothing before the caret: wrap to the last match in the range.
        var wrapStart = Math.Max(startLine, fromLine);
        for (var line = endLine; line >= wrapStart; line--)
        {
            budget.Check();
            if (LastMatch(pattern, doc.GetLine(line), int.MaxValue) is { } hit)
            {
                return new Match(line, hit.Column, hit.Length);
            }
        }

        return null;
    }

    /// <summary>How many (non-overlapping) matches there are in the whole document.</summary>
    public static int Count(IEditorDocument doc, string query, FindOptions options) =>
        CountInRange(doc, query, 0, doc.LineCount - 1, options);

    /// <summary>How many (non-overlapping) matches there are within a line range.</summary>
    public static int CountInRange(IEditorDocument doc, string query, long startLine, long endLine, FindOptions options)
    {
        if (!TryPrepare(doc, query, options, ref startLine, ref endLine, out var pattern))
        {
            return 0;
        }

        var budget = Budget.Start(pattern);
        var total = 0;
        for (var line = startLine; line <= endLine; line++)
        {
            budget.Check();
            foreach (var _ in pattern.Matches(doc.GetLine(line)))
            {
                total++;
            }
        }

        return total;
    }

    /// <summary>Replaces every (non-overlapping) match in the whole document, as one undoable step. Returns how many.</summary>
    public static int ReplaceAll(IEditorDocument doc, string query, string replacement, FindOptions options) =>
        ReplaceAllInRange(doc, query, replacement, 0, doc.LineCount - 1, options);

    /// <summary>
    /// Replaces every (non-overlapping) match within a line range, as one undoable step. Returns how many. Every
    /// changed line is computed before anything is applied, so a timeout part-way through changes nothing.
    /// </summary>
    public static int ReplaceAllInRange(IEditorDocument doc, string query, string replacement, long startLine, long endLine, FindOptions options)
    {
        if (!TryPrepare(doc, query, options, ref startLine, ref endLine, out var pattern))
        {
            return 0;
        }

        var budget = Budget.Start(pattern);
        var replaced = new Dictionary<long, string>();
        var memory = LineOps.WithFormats(doc);
        var replacedFormats = new Dictionary<long, LineFormat?>();
        List<(int Start, int Length, int NewLength)>? spans = memory == null ? null : [];
        long first = -1;
        long last = -1;
        var total = 0;

        for (var line = startLine; line <= endLine; line++)
        {
            budget.Check();
            var old = doc.GetLine(line);
            spans?.Clear();
            var (text, hits) = pattern.ReplaceInLine(old, replacement, spans);
            if (hits == 0)
            {
                continue;
            }

            replaced[line] = text;
            if (spans != null)
            {
                replacedFormats[line] = LineFormats.ReplaceSpans(memory!.GetFormat(line), old.Length, spans);
            }

            if (first < 0)
            {
                first = line;
            }

            last = line;
            total += hits;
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
            lines.Add(replaced.TryGetValue(first + i, out var text) ? text : doc.GetLine(first + i));
            formats?.Add(replacedFormats.TryGetValue(first + i, out var format) ? format : memory!.GetFormat(first + i));
        }

        LineOps.ReplaceWithFormats(doc, first, count, lines, formats);
        return total;
    }

    /// <summary>The last match in <paramref name="text"/> that starts before <paramref name="limit"/>, or null.</summary>
    private static SearchHitInLine? LastMatch(FindPattern pattern, string text, int limit)
    {
        SearchHitInLine? last = null;
        foreach (var hit in pattern.Matches(text))
        {
            if (hit.Column >= limit)
            {
                break;
            }

            last = hit;
        }

        return last;
    }

    /// <summary>
    /// Builds the pattern and clamps the range. False (search nothing) for an empty query or an empty or void
    /// range; an invalid pattern throws, because the caller should have rejected it already.
    /// </summary>
    private static bool TryPrepare(
        IEditorDocument doc, string query, FindOptions options, ref long startLine, ref long endLine, out FindPattern pattern)
    {
        pattern = null!;
        if (string.IsNullOrEmpty(query) || !ClampRange(doc, ref startLine, ref endLine))
        {
            return false;
        }

        if (!FindPattern.TryCreate(query, options, out var created, out var error))
        {
            throw new ArgumentException(error ?? FindPattern.MULTILINE_ERROR, nameof(query));
        }

        pattern = created;
        return true;
    }

    /// <summary>Clamps a line range to the document; returns false if the document is empty or the range is void.</summary>
    private static bool ClampRange(IEditorDocument doc, ref long startLine, ref long endLine)
    {
        if (doc.LineCount == 0)
        {
            return false;
        }

        startLine = Math.Clamp(startLine, 0, doc.LineCount - 1);
        endLine = Math.Clamp(endLine, 0, doc.LineCount - 1);
        return startLine <= endLine;
    }

    /// <summary>
    /// The whole-operation time budget for pattern searches. A plain search has none (it is a linear substring
    /// scan); a regex one stops after <see cref="AppConstants.REGEX_TOTAL_BUDGET_MS"/> even when every single
    /// match stays under its own timeout.
    /// </summary>
    private readonly struct Budget
    {
        private readonly Stopwatch? _clock;
        private readonly string _pattern;

        private Budget(Stopwatch? clock, string pattern)
        {
            _clock = clock;
            _pattern = pattern;
        }

        public static Budget Start(FindPattern pattern) =>
            new(pattern.Options.IsPattern ? Stopwatch.StartNew() : null, pattern.Query);

        public void Check()
        {
            if (_clock != null && _clock.ElapsedMilliseconds > AppConstants.REGEX_TOTAL_BUDGET_MS)
            {
                // The input is deliberately not attached: it is note text.
                throw new RegexMatchTimeoutException(string.Empty, _pattern, TimeSpan.FromMilliseconds(AppConstants.REGEX_TOTAL_BUDGET_MS));
            }
        }
    }
}
