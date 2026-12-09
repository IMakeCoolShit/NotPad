using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// Where among the V1 parts a clip dropped on the timeline goes: just before the part it was dropped in front of, found
/// again in the edit as it is when the clip is ready, so a change made while it was being made (a cut, a move, an undo)
/// does not send it somewhere else.
/// </summary>
/// <param name="Index">Its place when it was dropped: used only if <paramref name="Before"/> is gone by then.</param>
/// <param name="Before">The part it goes in front of; null for after the last part.</param>
internal readonly record struct PartPlace(int Index, TimeRange? Before)
{
    /// <summary>Its place among <paramref name="edits"/>' parts now.</summary>
    public int In(EditDecisionList edits) => Before switch
    {
        null => edits.PartOrder.Count,
        { } part when edits.PlaceOf(part) is var at and >= 0 => at,
        _ => Index
    };
}
