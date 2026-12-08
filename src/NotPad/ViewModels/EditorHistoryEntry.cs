using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>What kind of step a history entry is: it picks the entry's icon.</summary>
internal enum EditorHistoryKind
{
    Opened,
    Cut,
    DeletedPart,
    KeptOnly,
    Trimmed,
    Split,
    Joined,
    Restored,
    StartedOver,
}

/// <summary>
/// One step in the editor's history panel: what was done, in plain words, and the edit as it stood after it. The
/// history is the undo stack itself: undo, redo and a click on an entry all move to one of these.
/// </summary>
internal sealed partial class EditorHistoryEntry(EditorHistoryKind kind, string title, string resultText, EditDecisionList edits) : ObservableObject
{
    private const string AHEAD_DETAIL = "Undone · click to bring it back";
    private const string CURRENT_TIP = "This is where you are now";
    private const string EARLIER_TIP = "Go back to here. The steps after it stay in the list, greyed, until you make a new change.";
    private const string AHEAD_TIP = "Go forward to here. A new change made from an earlier step replaces the greyed steps.";

    public EditorHistoryKind Kind { get; } = kind;

    /// <summary>What was done: "Cut 0:12.0 – 0:19.0", "Split at 0:30.1", "Opened recording".</summary>
    public string Title { get; } = title;

    /// <summary>How long the result was after this step: "Result 0:31.0".</summary>
    public string ResultText { get; } = resultText;

    /// <summary>The whole edit as it stood after this step.</summary>
    internal EditDecisionList Edits { get; } = edits;

    /// <summary>True for the step the editor is on.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToolTip))]
    public partial bool IsCurrent { get; set; }

    /// <summary>True for a step that has been undone: greyed, and still a click away.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail), nameof(ToolTip))]
    public partial bool IsAhead { get; set; }

    /// <summary>The second line: the result's length, or that the step has been undone.</summary>
    public string Detail => IsAhead ? AHEAD_DETAIL : ResultText;

    public string ToolTip => IsCurrent ? CURRENT_TIP : IsAhead ? AHEAD_TIP : EARLIER_TIP;
}
