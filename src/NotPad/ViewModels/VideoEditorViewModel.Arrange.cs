using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// The Edit page's order of the parts: a part moved earlier or later in the result, from the buttons or by dragging it
/// along the timeline. The timeline stays in recorded time; each part is numbered with its place once the order changes.
/// Each move is one undo step and shows in Changes, where its × puts that part back.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string MOVED_PART_TITLE = "Moved part";
    internal const string RECORDED_ORDER_TITLE = "Play the parts in recorded order";
    private const string MOVE_TITLE_FORMAT = "Move part {0} {1}";
    private const string MOVED_DETAIL_FORMAT = "{0} {1}";
    private const string TO_START_TEXT = "to the start";
    private const string TO_END_TEXT = "to the end";
    private const string AFTER_FORMAT = "after the part at {0}";
    private const string PUT_BACK_TIP = "Put this part back where it was recorded";
    private const string ORDER_NO_PARTS_TEXT = "Split the recording into parts first; then you can change the order they play in.";
    private const string ORDER_PICK_TEXT = "Click a part on the timeline to select it.";
    private const string ORDER_PART_FORMAT = "The part {0} plays {1} of {2}.";
    private const string MOVE_EARLIER_TIP = "Play the selected part one place earlier";
    private const string MOVE_LATER_TIP = "Play the selected part one place later";
    private const string FIRST_ALREADY_TIP = "The selected part already plays first";
    private const string LAST_ALREADY_TIP = "The selected part already plays last";
    private const string FIRST_SUFFIX = "st";
    private const string SECOND_SUFFIX = "nd";
    private const string THIRD_SUFFIX = "rd";
    private const string OTHER_SUFFIX = "th";

    /// <summary>The parts in the order the result plays them, for the timeline's numbers.</summary>
    public IReadOnlyList<TimeRange> PartOrder => Edits?.PartOrder ?? [];

    /// <summary>True when there are parts to put in another order.</summary>
    public bool CanArrangeParts => !IsSaving && Edits is { PartOrder.Count: > 1 };

    /// <summary>True when the parts play in another order than recorded.</summary>
    public bool IsReordered => Edits is { IsReordered: true };

    /// <summary>What the order buttons act on, in words, or how to get going.</summary>
    public string ArrangeTargetText
    {
        get
        {
            if (Edits is not { PartOrder.Count: > 1 } edits)
            {
                return ORDER_NO_PARTS_TEXT;
            }

            if (ArrangeTarget() is not { } part)
            {
                return ORDER_PICK_TEXT;
            }

            return string.Format(
                CultureInfo.CurrentCulture, ORDER_PART_FORMAT, Range(part.StartMs, part.EndMs), Ordinal(edits.PlaceOf(part) + 1), edits.PartOrder.Count);
        }
    }

    public string MoveEarlierToolTip => ArrangeTarget() is { } part && Edits?.PlaceOf(part) == 0 ? FIRST_ALREADY_TIP : MOVE_EARLIER_TIP;

    public string MoveLaterToolTip => ArrangeTarget() is { } part && Edits is { } edits && edits.PlaceOf(part) == edits.PartOrder.Count - 1
        ? LAST_ALREADY_TIP
        : MOVE_LATER_TIP;

    /// <summary>Plays the selected part one place earlier.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveEarlier))]
    private void MovePartEarlier() => MoveBy(-1);

    /// <summary>Plays the selected part one place later.</summary>
    [RelayCommand(CanExecute = nameof(CanMoveLater))]
    private void MovePartLater() => MoveBy(1);

    /// <summary>Plays every part in the order it was recorded again.</summary>
    [RelayCommand(CanExecute = nameof(CanPlayInRecordedOrder))]
    private void PlayInRecordedOrder() => Apply(RECORDED_ORDER_TITLE, edits => edits.InRecordedOrder());

    /// <summary>
    /// A part dragged along the timeline and let go: <paramref name="part"/> now plays just before
    /// <paramref name="before"/>, or last when that is null.
    /// </summary>
    internal void MovePartBefore(TimeRange part, TimeRange? before)
    {
        if (Edits is not { } edits || IsSaving || edits.PlaceOf(part) < 0)
        {
            return;
        }

        var others = edits.PartOrder.Where(other => other != part).ToList();
        var place = before is { } target && others.IndexOf(target) is var index and >= 0 ? index : others.Count;
        MoveTo(part, place);
    }

    private bool CanMoveEarlier() => CanArrangeParts && ArrangeTarget() is { } part && Edits!.PlaceOf(part) > 0;

    private bool CanMoveLater() => CanArrangeParts && ArrangeTarget() is { } part && Edits!.PlaceOf(part) < Edits.PartOrder.Count - 1;

    private bool CanPlayInRecordedOrder() => !IsSaving && IsReordered;

    private void MoveBy(int step)
    {
        if (Edits is { } edits && ArrangeTarget() is { } part)
        {
            MoveTo(part, edits.PlaceOf(part) + step);
        }
    }

    private void MoveTo(TimeRange part, int place)
    {
        if (Edits is { } edits)
        {
            Apply(MoveTitle(edits, part, place), current => current.MovePart(part, place));
        }
    }

    /// <summary>"Move part 0:12.0 – 0:19.0 to the start": what moving <paramref name="part"/> to <paramref name="place"/> is called.</summary>
    private static string MoveTitle(EditDecisionList edits, TimeRange part, int place)
    {
        var last = edits.PartOrder.Count - 1;
        var where = place <= 0 ? TO_START_TEXT : place >= last ? TO_END_TEXT : null;
        if (where == null)
        {
            var others = edits.PartOrder.Where(other => other != part).ToList();
            where = string.Format(CultureInfo.CurrentCulture, AFTER_FORMAT, DurationConverter.FormatTenths(others[place - 1].StartMs));
        }

        return string.Format(CultureInfo.CurrentCulture, MOVE_TITLE_FORMAT, Range(part.StartMs, part.EndMs), where);
    }

    /// <summary>The part the order buttons move: the selected part, or with nothing selected the one under the playhead.</summary>
    private TimeRange? ArrangeTarget()
    {
        if (Edits is not { PartOrder.Count: > 1 } edits)
        {
            return null;
        }

        if (HasSelection)
        {
            var selected = new TimeRange(SelectionRange!.Value.StartMs, SelectionRange!.Value.EndMs);
            return edits.PlaceOf(selected) >= 0 ? selected : null;
        }

        var at = (long)PositionMs;
        foreach (var part in edits.Segments)
        {
            if (part.Contains(at))
            {
                return part;
            }
        }

        return null;
    }

    /// <summary>"1st", "2nd", "3rd", "4th"…</summary>
    internal static string Ordinal(int number)
    {
        var suffix = (number % 100) is >= 11 and <= 13 ? OTHER_SUFFIX
            : (number % 10) switch
            {
                1 => FIRST_SUFFIX,
                2 => SECOND_SUFFIX,
                3 => THIRD_SUFFIX,
                _ => OTHER_SUFFIX
            };
        return number.ToString(CultureInfo.CurrentCulture) + suffix;
    }

    /// <summary>The moved parts as Changes lists them: "Moved part", "0:12.0 – 0:19.0 to the start".</summary>
    private static IEnumerable<EditorChange> ToOrderChanges(EditDecisionList edits)
    {
        foreach (var part in edits.MovedParts.Where(part => !IsInClip(edits, part)))
        {
            var place = edits.PlaceOf(part);
            var where = place == 0 ? TO_START_TEXT
                : place == edits.PartOrder.Count - 1 ? TO_END_TEXT
                : string.Format(CultureInfo.CurrentCulture, AFTER_FORMAT, DurationConverter.FormatTenths(edits.PartOrder[place - 1].StartMs));
            yield return new EditorChange(
                EditorChangeKind.MovedPart,
                part.StartMs,
                part.EndMs,
                MOVED_PART_TITLE,
                string.Format(CultureInfo.CurrentCulture, MOVED_DETAIL_FORMAT, Range(part.StartMs, part.EndMs), where),
                PUT_BACK_TIP);
        }
    }

    /// <summary>Puts a moved part back from Changes, or returns false when <paramref name="change"/> is not one.</summary>
    private bool RemoveOrderChange(EditorChange change)
    {
        if (change.Kind != EditorChangeKind.MovedPart)
        {
            return false;
        }

        Apply(Removing(change.Title), edits => edits.PutBack(new TimeRange(change.StartMs, change.EndMs)));
        return true;
    }

    /// <summary>The order buttons and words follow the edit, the selection and the playhead's part.</summary>
    private void RaiseArrangeChanged()
    {
        OnPropertyChanged(nameof(PartOrder));
        OnPropertyChanged(nameof(CanArrangeParts));
        OnPropertyChanged(nameof(IsReordered));
        OnPropertyChanged(nameof(ArrangeTargetText));
        OnPropertyChanged(nameof(MoveEarlierToolTip));
        OnPropertyChanged(nameof(MoveLaterToolTip));
        MovePartEarlierCommand.NotifyCanExecuteChanged();
        MovePartLaterCommand.NotifyCanExecuteChanged();
        PlayInRecordedOrderCommand.NotifyCanExecuteChanged();
    }
}
