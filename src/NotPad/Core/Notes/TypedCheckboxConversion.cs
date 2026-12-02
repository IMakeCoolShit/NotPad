namespace NotPad.Core.Notes;

/// <summary>Edit &gt; Convert Typed Checkboxes to Functions: <c>- [ ] a</c> becomes <c>a</c> marked To do.</summary>
/// <remarks>
/// <para>
/// Typed checkboxes are plain text now; this turns the ones already in a note into functions on request, never on its
/// own. The whole marker (bullet, brackets and the space after them) goes, the indent stays, the rest of the line is
/// untouched. <c>[ ]</c> gives To do, <c>[x]</c> or <c>[X]</c> Done, replacing any function the line had.
/// </para>
/// <para>
/// Pure, so it is tested without the editor. The companion <see cref="TypedCheckboxResult"/> lives in this file because
/// nothing else produces it.
/// </para>
/// </remarks>
internal static class TypedCheckboxConversion
{
    // TodoLine.MarkColumn points inside "[ ]": the bullet, its space and the "[" come before it.
    private const int MARK_COLUMN_AFTER_INDENT = 3;

    /// <summary>The lines from the first to the last typed checkbox, converted, or null when there are none.</summary>
    public static TypedCheckboxResult? Convert(IReadOnlyList<string> lines, IReadOnlyList<LineFunction> functions)
    {
        var first = -1;
        var last = -1;
        var converted = 0;
        Dictionary<int, (string Line, LineFunction Function)> changes = new();

        for (var i = 0; i < lines.Count; i++)
        {
            if (!TodoSyntax.TryParse(lines[i], out var todo))
            {
                continue;
            }

            var indent = lines[i][..(todo.MarkColumn - MARK_COLUMN_AFTER_INDENT)];
            changes[i] = (indent + todo.Text, todo.IsDone ? LineFunction.Done : LineFunction.ToDo);
            converted++;
            if (first < 0)
            {
                first = i;
            }

            last = i;
        }

        if (converted == 0)
        {
            return null;
        }

        var count = last - first + 1;
        var newLines = new string[count];
        var newFunctions = new LineFunction[count];
        for (var i = 0; i < count; i++)
        {
            var index = first + i;
            if (changes.TryGetValue(index, out var change))
            {
                newLines[i] = change.Line;
                newFunctions[i] = change.Function;
            }
            else
            {
                newLines[i] = lines[index];
                newFunctions[i] = index < functions.Count ? functions[index] : LineFunction.None;
            }
        }

        return new TypedCheckboxResult(first, newLines, newFunctions, converted);
    }
}

/// <summary>A conversion's replacement for the lines <paramref name="FirstLine"/> onwards, as one edit.</summary>
/// <param name="FirstLine">Zero-based index of the first converted line.</param>
/// <param name="Lines">The replacement lines, from the first to the last converted line inclusive.</param>
/// <param name="Functions">One function per replacement line.</param>
/// <param name="Converted">How many typed checkboxes were converted.</param>
internal sealed record TypedCheckboxResult(int FirstLine, IReadOnlyList<string> Lines, IReadOnlyList<LineFunction> Functions, int Converted);
