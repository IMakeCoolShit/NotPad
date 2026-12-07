namespace NotPad.Views.Controls;

/// <summary>
/// A moment on one of the editor's lanes picked by the pointer, at <see cref="SourceMs"/>: a click that selects the part
/// there, a split point's × that joins it, or where the lane menu was opened. <see cref="ReachMs"/> is the pointer's
/// slop in time, so something drawn near the moment can be found from it.
/// </summary>
internal sealed class PartClickedEventArgs(long sourceMs, long reachMs = 0) : EventArgs
{
    public long SourceMs { get; } = sourceMs;

    public long ReachMs { get; } = reachMs;
}
