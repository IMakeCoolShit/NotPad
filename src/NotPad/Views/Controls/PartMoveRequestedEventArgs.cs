using NotPad.Core.Recording.Editing;

namespace NotPad.Views.Controls;

/// <summary>A part was dragged along the timeline and let go: play <see cref="Part"/> just before <see cref="Before"/>, or last.</summary>
internal sealed class PartMoveRequestedEventArgs(TimeRange part, TimeRange? before) : EventArgs
{
    public TimeRange Part { get; } = part;

    /// <summary>The part it now plays just before; null plays it last.</summary>
    public TimeRange? Before { get; } = before;
}
