using NotPad.Core.Recording.Editing;

namespace NotPad.Views.Controls;

/// <summary>A sound fade handle dragged on the sound lane: the fade at <see cref="EdgeMs"/> is now <see cref="LengthMs"/> long.</summary>
internal sealed class PartFadeDraggedEventArgs(long edgeMs, FadeEdge edge, long lengthMs) : EventArgs
{
    /// <summary>The part's start (a fade in) or end (a fade out), in source time.</summary>
    public long EdgeMs { get; } = edgeMs;

    public FadeEdge Edge { get; } = edge;

    /// <summary>How long the fade now takes; 0 when it was dragged back to the edge.</summary>
    public long LengthMs { get; } = lengthMs;
}

/// <summary>A part's volume line dragged on the sound lane: <see cref="Part"/> now plays at <see cref="Gain"/>.</summary>
internal sealed class PartVolumeDraggedEventArgs(TimeRange part, double gain) : EventArgs
{
    public TimeRange Part { get; } = part;

    /// <summary>1 as recorded.</summary>
    public double Gain { get; } = gain;
}
