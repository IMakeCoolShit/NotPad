namespace NotPad.Core.Notes;

/// <summary>Carries line functions from an old text to a new one by matching line text.</summary>
/// <remarks>
/// <para>
/// Used where a whole body is replaced from outside the editor (a file reloaded from disk, a folder-sync import, a
/// write by a program that knows nothing about functions). Unchanged lines keep their function, also when lines were
/// inserted or removed around them; a line that moved keeps its function when its exact text reappears; an edited
/// line loses it, because its text no longer identifies it.
/// </para>
/// <para>
/// The unchanged head and tail are matched by index first, so only the changed middle is diffed (<see cref="LineDiff"/>):
/// an append or a trailing trim costs one pass, and the diff's line cap applies to what changed, not to the note. Past
/// the diff's bounds each function goes to the nearest unclaimed new line with identical non-blank text instead. Blank
/// lines are interchangeable, so a function on a blank line survives only as part of an unchanged run.
/// </para>
/// </remarks>
internal static class LineFunctionRemap
{
    /// <summary>The functions for <paramref name="newLines"/>, one per line (None where nothing carried over).</summary>
    public static LineFunction[] Map(
        IReadOnlyList<string> oldLines, IReadOnlyList<LineFunction> oldFunctions, IReadOnlyList<string> newLines)
    {
        var result = new LineFunction[newLines.Count];
        var moving = new bool[oldLines.Count];
        var any = false;
        for (var i = 0; i < moving.Length; i++)
        {
            moving[i] = FunctionAt(oldFunctions, i) != LineFunction.None;
            any |= moving[i];
        }

        if (!any)
        {
            return result;
        }

        var lineMap = MapLines(oldLines, newLines, moving);
        for (var i = 0; i < lineMap.Length; i++)
        {
            if (moving[i] && lineMap[i] >= 0)
            {
                result[lineMap[i]] = oldFunctions[i];
            }
        }

        return result;
    }

    /// <summary>
    /// Where each old line went in <paramref name="newLines"/>, or -1. An unchanged line (head, tail or a diff match) maps
    /// to its counterpart; a removed line marked in <paramref name="moving"/> maps to the nearest unclaimed added line with
    /// the same non-blank text. Other lines map to -1.
    /// </summary>
    public static int[] MapLines(IReadOnlyList<string> oldLines, IReadOnlyList<string> newLines, IReadOnlyList<bool> moving)
    {
        var result = new int[oldLines.Count];
        Array.Fill(result, -1);

        var head = 0;
        var shorter = Math.Min(oldLines.Count, newLines.Count);
        while (head < shorter && string.Equals(oldLines[head], newLines[head], StringComparison.Ordinal))
        {
            result[head] = head;
            head++;
        }

        var tail = 0;
        while (tail < shorter - head
            && string.Equals(oldLines[oldLines.Count - 1 - tail], newLines[newLines.Count - 1 - tail], StringComparison.Ordinal))
        {
            result[oldLines.Count - 1 - tail] = newLines.Count - 1 - tail;
            tail++;
        }

        var oldMiddle = Slice(oldLines, head, oldLines.Count - head - tail);
        var newMiddle = Slice(newLines, head, newLines.Count - head - tail);
        if (oldMiddle.Length == 0 || newMiddle.Length == 0)
        {
            return result;   // pure insertion or removal: nothing in the middle can be matched
        }

        var diff = LineDiff.Compute(oldMiddle, newMiddle);
        List<(int OldIndex, string Text)> removed = [];
        Dictionary<string, List<int>> added = new(StringComparer.Ordinal);
        if (diff.TooLarge)
        {
            // Past the diff's bounds: every middle line is treated as removed and re-added, matched by text.
            for (var i = 0; i < oldMiddle.Length; i++)
            {
                AddMoving(removed, moving, head + i, oldMiddle[i]);
            }

            for (var i = 0; i < newMiddle.Length; i++)
            {
                AddCandidate(added, newMiddle[i], head + i);
            }
        }
        else
        {
            foreach (var line in diff.Lines)
            {
                switch (line.Kind)
                {
                    case DiffKind.Same:
                        result[head + line.OldLine!.Value - 1] = head + line.NewLine!.Value - 1;
                        break;
                    case DiffKind.Removed:
                        AddMoving(removed, moving, head + line.OldLine!.Value - 1, line.Text);
                        break;
                    case DiffKind.Added:
                        AddCandidate(added, line.Text, head + line.NewLine!.Value - 1);
                        break;
                }
            }
        }

        if (removed.Count > 0 && added.Count > 0)
        {
            ClaimNearest(removed, added, newLines.Count, result);
        }

        return result;
    }

    /// <summary>
    /// Rebuilds the functions of a row whose stored value no longer matched its text, from that value's decode
    /// (<paramref name="stored"/>, with the lines it <paramref name="relocated"/> onto) and the functions an open buffer
    /// carries over by diff (<paramref name="mapped"/>). Null when no line has a function.
    /// </summary>
    /// <remarks>
    /// The stored value wins where it still finds its line, so another copy's change survives a writer that knows nothing
    /// about functions. A relocation is only a nearest-copy guess among identical lines, so where the diff put the same
    /// function on another copy of that text, the diff's line is taken instead. Lines the stored value leaves without a
    /// function take the diff's, except on text a relocated entry already landed on, which would duplicate it.
    /// </remarks>
    public static LineFunction[]? MergeRebuilt(
        LineFunction[]? stored, bool[]? relocated, LineFunction[] mapped, IReadOnlyList<string> newLines)
    {
        var merged = stored == null ? new LineFunction[newLines.Count] : (LineFunction[])stored.Clone();
        HashSet<string>? relocatedTexts = null;
        if (stored != null && relocated != null)
        {
            // The diff's spare lines, by text and function, in line order.
            Dictionary<(string Text, LineFunction Function), Queue<int>> spare = [];
            for (var i = 0; i < newLines.Count; i++)
            {
                if (mapped[i] != LineFunction.None && stored[i] == LineFunction.None)
                {
                    var key = (newLines[i], mapped[i]);
                    if (!spare.TryGetValue(key, out var queue))
                    {
                        queue = new Queue<int>();
                        spare[key] = queue;
                    }

                    queue.Enqueue(i);
                }
            }

            relocatedTexts = new HashSet<string>(StringComparer.Ordinal);
            for (var r = 0; r < newLines.Count; r++)
            {
                if (!relocated[r])
                {
                    continue;
                }

                relocatedTexts.Add(newLines[r]);
                if (mapped[r] != stored[r]
                    && spare.TryGetValue((newLines[r], stored[r]), out var queue)
                    && queue.TryDequeue(out var target))
                {
                    merged[target] = stored[r];
                    merged[r] = LineFunction.None;
                }
            }
        }

        var any = false;
        for (var i = 0; i < merged.Length; i++)
        {
            if (merged[i] == LineFunction.None
                && (stored == null || stored[i] == LineFunction.None)
                && mapped[i] != LineFunction.None
                && relocatedTexts?.Contains(newLines[i]) != true)
            {
                merged[i] = mapped[i];
            }

            any |= merged[i] != LineFunction.None;
        }

        return any ? merged : null;
    }

    /// <summary>Gives each moving line the nearest unclaimed new line with its text, in order of the old lines.</summary>
    private static void ClaimNearest(
        List<(int OldIndex, string Text)> moving, Dictionary<string, List<int>> candidatesByText, int lineCount, int[] result)
    {
        var claimed = new bool[lineCount];
        Dictionary<string, NearestUnclaimed> pickers = new(StringComparer.Ordinal);
        foreach (var (oldIndex, text) in moving)
        {
            if (!candidatesByText.TryGetValue(text, out var candidates))
            {
                continue;
            }

            if (!pickers.TryGetValue(text, out var picker))
            {
                picker = new NearestUnclaimed(candidates);
                pickers[text] = picker;
            }

            result[oldIndex] = picker.Claim(oldIndex, claimed);
        }
    }

    /// <summary>Blank lines are interchangeable, so they never move by text.</summary>
    private static void AddMoving(List<(int OldIndex, string Text)> removed, IReadOnlyList<bool> moving, int oldIndex, string text)
    {
        if (oldIndex < moving.Count && moving[oldIndex] && !string.IsNullOrWhiteSpace(text))
        {
            removed.Add((oldIndex, text));
        }
    }

    private static void AddCandidate(Dictionary<string, List<int>> candidates, string text, int index)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (!candidates.TryGetValue(text, out var indexes))
        {
            indexes = [];
            candidates[text] = indexes;
        }

        indexes.Add(index);
    }

    private static string[] Slice(IReadOnlyList<string> lines, int start, int count)
    {
        var slice = new string[count];
        for (var i = 0; i < count; i++)
        {
            slice[i] = lines[start + i];
        }

        return slice;
    }

    private static LineFunction FunctionAt(IReadOnlyList<LineFunction> functions, int index) =>
        index >= 0 && index < functions.Count ? functions[index] : LineFunction.None;
}
