using NotPad.Core.Recording.Editing;

namespace NotPad.Views.Controls;

/// <summary>An end handle of the timeline was dragged and let go: keep <see cref="Range"/> as the outer ends.</summary>
internal sealed class TrimRequestedEventArgs(TimeRange range) : EventArgs
{
    public TimeRange Range { get; } = range;
}
