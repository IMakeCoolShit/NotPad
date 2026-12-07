namespace NotPad.Views.Controls;

/// <summary>The timeline was clicked without dragging, at <see cref="SourceMs"/>: select the part there.</summary>
internal sealed class PartClickedEventArgs(long sourceMs) : EventArgs
{
    public long SourceMs { get; } = sourceMs;
}
