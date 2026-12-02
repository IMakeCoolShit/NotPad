namespace NotPad.Core.Notes;

/// <summary>Names, groupings and the Ctrl+Enter cycle of <see cref="LineFunction"/>.</summary>
internal static class LineFunctions
{
    public const string NONE_NAME = "None";
    public const string TODO_NAME = "To do";
    public const string IN_PROGRESS_NAME = "In progress";
    public const string IN_REVIEW_NAME = "In for review";
    public const string DONE_NAME = "Done";
    public const string COMMENT_NAME = "Comment";
    public const string NOTE_NAME = "Note";

    /// <summary>The functions a menu offers, in order; "None" is added by the menu after a separator.</summary>
    public static IReadOnlyList<LineFunction> MenuOrder { get; } =
        [LineFunction.ToDo, LineFunction.InProgress, LineFunction.InReview, LineFunction.Done, LineFunction.Comment, LineFunction.Note];

    /// <summary>The functions that make a line a todo, in the Todos panel's group order.</summary>
    public static IReadOnlyList<LineFunction> TodoStates { get; } =
        [LineFunction.ToDo, LineFunction.InProgress, LineFunction.InReview, LineFunction.Done];

    public static string DisplayName(LineFunction function) => function switch
    {
        LineFunction.ToDo => TODO_NAME,
        LineFunction.InProgress => IN_PROGRESS_NAME,
        LineFunction.InReview => IN_REVIEW_NAME,
        LineFunction.Done => DONE_NAME,
        LineFunction.Comment => COMMENT_NAME,
        LineFunction.Note => NOTE_NAME,
        _ => NONE_NAME
    };

    public static bool IsTodoState(LineFunction function) => IsOpen(function) || function == LineFunction.Done;

    /// <summary>True for a todo that is not done yet: To do, In progress, In for review.</summary>
    public static bool IsOpen(LineFunction function) =>
        function is LineFunction.ToDo or LineFunction.InProgress or LineFunction.InReview;

    /// <summary>True when Enter at the end of such a line gives the new line the same function.</summary>
    public static bool ContinuesOnEnter(LineFunction function) => IsOpen(function);

    /// <summary>
    /// The function Ctrl+Enter, the quick tick, sets on all of <paramref name="current"/>: every line open (To do, In
    /// progress, In for review) becomes Done, every line Done becomes None, anything else (a mix of open and not open,
    /// none, Comment, no lines) becomes To do.
    /// </summary>
    public static LineFunction NextInCycle(IEnumerable<LineFunction> current)
    {
        var any = false;
        var allOpen = true;
        var allDone = true;
        foreach (var function in current)
        {
            any = true;
            allOpen &= IsOpen(function);
            allDone &= function == LineFunction.Done;
        }

        if (!any)
        {
            return LineFunction.ToDo;
        }

        if (allOpen)
        {
            return LineFunction.Done;
        }

        return allDone ? LineFunction.None : LineFunction.ToDo;
    }
}
