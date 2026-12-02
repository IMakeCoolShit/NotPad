using System.Text.RegularExpressions;

namespace NotPad.Core.Notes;

/// <summary>Line edits for lists: continuing a bullet list on Enter.</summary>
/// <remarks>
/// <para>
/// Pure text rules over document lines (which never carry their line break), so the editor, its tests and any later
/// caller agree on what Enter does. A bullet is <c>- x</c> or <c>* x</c>, the bullet with a space after it.
/// </para>
/// <para>
/// Todos are line functions now (see <see cref="LineFunction"/>); a typed <c>- [ ]</c> is plain text and continues as a
/// <c>- </c> bullet.
/// </para>
/// <para>
/// <b>Only lists continue.</b> There is no general auto-indent: Enter on any other line is a plain break, so the
/// continued line copies the indent of the line it continues and nothing else changes.
/// </para>
/// </remarks>
internal static partial class ListEditing
{
    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<bullet>[-*]) (?<text>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex BulletPattern();

    /// <summary>What Enter does at the end of a list line, or null when the line is not a list line.</summary>
    /// <remarks>A bullet continues with the same bullet at the same indent; an item with no text ends the list instead.</remarks>
    public static ListContinuation? Continue(string line)
    {
        var bullet = BulletPattern().Match(line);
        if (!bullet.Success)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(bullet.Groups["text"].Value))
        {
            return new ListContinuation(EndsList: true, string.Empty);
        }

        return new ListContinuation(EndsList: false, "\n" + bullet.Groups["indent"].Value + bullet.Groups["bullet"].Value + " ");
    }
}

/// <summary>Enter at the end of a list line: end the list (the line becomes empty) or insert <see cref="InsertText"/> at the caret.</summary>
/// <remarks>A companion of <see cref="ListEditing"/>, kept in its file.</remarks>
/// <param name="EndsList">True when the line held an empty item: it is cleared and the list ends.</param>
/// <param name="InsertText">The line break and the next item's marker, when <paramref name="EndsList"/> is false.</param>
internal readonly record struct ListContinuation(bool EndsList, string InsertText);
