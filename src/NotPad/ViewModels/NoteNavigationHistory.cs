namespace NotPad.ViewModels;

/// <summary>The Back and Forward stacks of jumps between notes, bounded, for this session only.</summary>
/// <remarks>
/// <para>
/// Pure bookkeeping: the shell decides what counts as a jump (the quick switcher,
/// a search hit) and whether an entry can still be opened. Tab clicks are not history.
/// </para>
/// <para>
/// Entries are records and compare by value, so two visits to the same place are equal. Removal therefore goes by
/// the last index of the entry <see cref="Peek"/> returned, never <c>List.Remove</c>, which would take the first equal one.
/// </para>
/// </remarks>
internal sealed class NoteNavigationHistory
{
    private const int MAX_NAVIGATION_HISTORY = 50;

    private readonly List<NoteHistoryEntry> _back = [];
    private readonly List<NoteHistoryEntry> _forward = [];

    public bool CanGoBack => _back.Count > 0;

    public bool CanGoForward => _forward.Count > 0;

    /// <summary>A new jump away from <paramref name="origin"/>: it goes on the Back stack and Forward is cleared.</summary>
    public void Record(NoteHistoryEntry origin)
    {
        Push(_back, origin);
        _forward.Clear();
    }

    /// <summary>The entry Back (or Forward) would go to, or null when there is none.</summary>
    public NoteHistoryEntry? Peek(bool back)
    {
        var stack = back ? _back : _forward;
        return stack.Count == 0 ? null : stack[^1];
    }

    /// <summary>Removes an entry that can no longer be opened from its stack.</summary>
    public void Drop(bool back, NoteHistoryEntry entry) => RemoveLast(back ? _back : _forward, entry);

    /// <summary>
    /// Completes a step to <paramref name="entry"/>: it leaves its stack, and <paramref name="current"/> (where the user
    /// was) goes on the opposite one so the step can be undone.
    /// </summary>
    public void Step(bool back, NoteHistoryEntry entry, NoteHistoryEntry? current)
    {
        RemoveLast(back ? _back : _forward, entry);
        if (current != null)
        {
            Push(back ? _forward : _back, current);
        }
    }

    /// <summary>Removes every entry for a deleted note from both stacks.</summary>
    /// <remarks>
    /// Removing <c>B</c> from <c>A, B, A</c> would leave two <c>A</c> entries side by side, and Back from the first would
    /// look like it did nothing; where a removal joins two entries for one note, only the newer stays. Same-note entries
    /// that were already side by side (two text links followed inside one note) are real history and are kept.
    /// </remarks>
    public void Forget(Guid noteId)
    {
        RemoveNote(_back, noteId);
        RemoveNote(_forward, noteId);
    }

    private static void RemoveNote(List<NoteHistoryEntry> stack, Guid noteId)
    {
        List<NoteHistoryEntry> kept = [];
        var removedSinceLast = false;
        foreach (var entry in stack)
        {
            if (entry.NoteId == noteId)
            {
                removedSinceLast = true;
                continue;
            }

            if (removedSinceLast && kept.Count > 0 && kept[^1].NoteId == entry.NoteId)
            {
                kept.RemoveAt(kept.Count - 1);
            }

            kept.Add(entry);
            removedSinceLast = false;
        }

        stack.Clear();
        stack.AddRange(kept);
    }

    private static void Push(List<NoteHistoryEntry> stack, NoteHistoryEntry entry)
    {
        stack.Add(entry);
        if (stack.Count > MAX_NAVIGATION_HISTORY)
        {
            stack.RemoveRange(0, stack.Count - MAX_NAVIGATION_HISTORY);
        }
    }

    private static void RemoveLast(List<NoteHistoryEntry> stack, NoteHistoryEntry entry)
    {
        var at = stack.LastIndexOf(entry);
        if (at >= 0)
        {
            stack.RemoveAt(at);
        }
    }
}
