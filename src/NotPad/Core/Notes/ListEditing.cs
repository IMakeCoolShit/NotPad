using System.Text.RegularExpressions;

namespace NotPad.Core.Notes;

/// <summary>Line edits for lists: continuing a bullet list on Enter.</summary>
/// <remarks>
/// Pure text rules over lines (without line breaks), so the editor and its tests agree on what Enter does. A bullet is
/// <c>- </c> or <c>* </c>; a typed <c>- [ ]</c> is plain text and continues as a <c>- </c> bullet (todos are
/// <see cref="LineFunction"/>s). Only lists continue: there is no general auto-indent.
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
