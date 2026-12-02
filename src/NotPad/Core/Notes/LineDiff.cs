namespace NotPad.Core.Notes;

/// <summary>Line-by-line diff of two texts (Myers' O(ND) algorithm), for comparing a note with a kept version.</summary>
/// <remarks>
/// <para>
/// The common head and tail are stripped before the search, so an edit in the middle of a long note costs what
/// the edit costs, not what the note costs.
/// </para>
/// <para>
/// <b>Bounded in time and memory.</b> More than <see cref="AppConstants.MAX_DIFF_LINES"/> lines on either side,
/// or more than <see cref="MAX_EDIT_DISTANCE"/> differing lines, returns
/// <see cref="LineDiffResult.TooLargeToCompare"/> instead of a diff: the search keeps one frontier per edit step
/// for the backtrack, which grows with the square of the edit distance. Restoring still works without a diff.
/// </para>
/// </remarks>
internal static class LineDiff
{
    /// <summary>Most differing lines a diff is computed for; the backtrack trace then stays near 16 MB.</summary>
    internal const int MAX_EDIT_DISTANCE = 2_000;

    public static LineDiffResult Compute(string oldText, string newText)
    {
        var oldLines = SplitLines(oldText);
        var newLines = SplitLines(newText);
        if (oldLines == null || newLines == null)
        {
            return LineDiffResult.TooLargeToCompare;
        }

        return Compute(oldLines, newLines);
    }

    /// <summary>Diffs two texts already split into lines, as a document holds them (line functions use this).</summary>
    /// <remarks>Either side longer than <see cref="AppConstants.MAX_DIFF_LINES"/> is too large, as for the string overload.</remarks>
    internal static LineDiffResult Compute(IReadOnlyList<string> oldLines, IReadOnlyList<string> newLines)
    {
        if (oldLines.Count > AppConstants.MAX_DIFF_LINES || newLines.Count > AppConstants.MAX_DIFF_LINES)
        {
            return LineDiffResult.TooLargeToCompare;
        }

        var head = 0;
        while (head < oldLines.Count && head < newLines.Count && string.Equals(oldLines[head], newLines[head], StringComparison.Ordinal))
        {
            head++;
        }

        var tail = 0;
        while (tail < oldLines.Count - head
            && tail < newLines.Count - head
            && string.Equals(oldLines[oldLines.Count - tail - 1], newLines[newLines.Count - tail - 1], StringComparison.Ordinal))
        {
            tail++;
        }

        var middle = Search(oldLines, newLines, head, oldLines.Count - head - tail, newLines.Count - head - tail);
        if (middle == null)
        {
            return LineDiffResult.TooLargeToCompare;
        }

        List<DiffLine> lines = new(head + middle.Count + tail);
        for (var i = 0; i < head; i++)
        {
            lines.Add(new DiffLine(DiffKind.Same, i + 1, i + 1, oldLines[i]));
        }

        lines.AddRange(middle);
        for (var i = tail; i > 0; i--)
        {
            lines.Add(new DiffLine(DiffKind.Same, oldLines.Count - i + 1, newLines.Count - i + 1, oldLines[oldLines.Count - i]));
        }

        return new LineDiffResult(false, lines);
    }

    /// <summary>The lines of <paramref name="text"/>, none for empty text, or null past the line cap.</summary>
    private static List<string>? SplitLines(string text)
    {
        List<string> lines = [];
        if (text.Length == 0)
        {
            return lines;
        }

        foreach (var (start, length) in TextLines.Enumerate(text))
        {
            if (lines.Count == AppConstants.MAX_DIFF_LINES)
            {
                return null;
            }

            lines.Add(text.Substring(start, length));
        }

        return lines;
    }

    /// <summary>Diffs <paramref name="n"/> old and <paramref name="m"/> new lines starting at <paramref name="offset"/>.</summary>
    private static List<DiffLine>? Search(IReadOnlyList<string> a, IReadOnlyList<string> b, int offset, int n, int m)
    {
        var max = n + m;
        var limit = Math.Min(max, MAX_EDIT_DISTANCE);
        var v = new int[(2 * max) + 3];
        var center = max + 1;
        List<int[]> trace = [];

        for (var d = 0; d <= limit; d++)
        {
            // The frontier as it stood before step d, over the diagonals step d reads: -(d+1)..d+1.
            var snapshot = new int[(2 * d) + 3];
            Array.Copy(v, center - d - 1, snapshot, 0, snapshot.Length);
            trace.Add(snapshot);

            for (var k = -d; k <= d; k += 2)
            {
                var x = k == -d || (k != d && v[center + k - 1] < v[center + k + 1])
                    ? v[center + k + 1]
                    : v[center + k - 1] + 1;
                var y = x - k;
                while (x < n && y < m && string.Equals(a[offset + x], b[offset + y], StringComparison.Ordinal))
                {
                    x++;
                    y++;
                }

                v[center + k] = x;
                if (x >= n && y >= m)
                {
                    return Backtrack(a, b, offset, n, m, trace);
                }
            }
        }

        return null;
    }

    private static List<DiffLine> Backtrack(IReadOnlyList<string> a, IReadOnlyList<string> b, int offset, int n, int m, List<int[]> trace)
    {
        List<DiffLine> reversed = [];
        var x = n;
        var y = m;

        for (var d = trace.Count - 1; d >= 0; d--)
        {
            var frontier = trace[d];
            var k = x - y;
            var down = k == -d || (k != d && frontier[k - 1 + d + 1] < frontier[k + 1 + d + 1]);
            var previousK = down ? k + 1 : k - 1;
            var previousX = frontier[previousK + d + 1];
            var previousY = previousX - previousK;

            while (x > previousX && y > previousY)
            {
                x--;
                y--;
                reversed.Add(new DiffLine(DiffKind.Same, offset + x + 1, offset + y + 1, a[offset + x]));
            }

            if (d == 0)
            {
                break;
            }

            if (down)
            {
                reversed.Add(new DiffLine(DiffKind.Added, null, offset + y, b[offset + y - 1]));
            }
            else
            {
                reversed.Add(new DiffLine(DiffKind.Removed, offset + x, null, a[offset + x - 1]));
            }

            x = previousX;
            y = previousY;
        }

        reversed.Reverse();
        return reversed;
    }
}
