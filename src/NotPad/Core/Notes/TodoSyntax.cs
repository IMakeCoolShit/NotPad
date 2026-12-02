using System.Text.RegularExpressions;

namespace NotPad.Core.Notes;

/// <summary>Recognises typed Markdown task lines: <c>- [ ] item</c>, <c>* [x] item</c>, indented or not.</summary>
/// <remarks>
/// Typed checkboxes are plain text: todos are line functions (see <see cref="LineFunction"/>). This is used only by
/// Convert Typed Checkboxes to Functions (<see cref="TypedCheckboxConversion"/>) and by note-link anchors, which skip the marker.
/// A space is required after the bullet, and after the closing bracket unless the line ends there, as in CommonMark
/// task lines: <c>-[ ] x</c> and <c>- [ ]x</c> are ordinary text, while <c>- [ ]</c> (an empty item whose trailing space
/// was trimmed) still is one.
/// </remarks>
internal static partial class TodoSyntax
{
    private const char OPEN_MARK = ' ';

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<bullet>[-*]) \[(?<mark>[ xX])\](?: (?<text>.*))?$", RegexOptions.CultureInvariant)]
    private static partial Regex TodoPattern();

    /// <summary>Parses <paramref name="line"/> (without its line break) as a task item.</summary>
    public static bool TryParse(string line, out TodoLine todo)
    {
        var match = TodoPattern().Match(line);
        if (!match.Success)
        {
            todo = default;
            return false;
        }

        var mark = match.Groups["mark"];
        todo = new TodoLine(mark.Value[0] != OPEN_MARK, match.Groups["text"].Value, mark.Index);
        return true;
    }
}
