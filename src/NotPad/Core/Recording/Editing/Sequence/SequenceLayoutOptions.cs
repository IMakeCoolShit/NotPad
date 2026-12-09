namespace NotPad.Core.Recording.Editing.Sequence;

/// <summary>What the timeline's layout needs besides the edit itself.</summary>
/// <param name="RecordingName">What the recording's own parts are called on V1.</param>
/// <param name="QuietRanges">The quiet stretches found (source time), marked on A1; empty while they are not shown.</param>
/// <param name="SnapSourceMs">More moments (source time) a drag snaps to, such as the marks; those cut away are left out.</param>
internal sealed record SequenceLayoutOptions(string RecordingName, IReadOnlyList<TimeRange> QuietRanges, IReadOnlyList<long>? SnapSourceMs = null)
{
    /// <summary>No name, nothing quiet, no more snap points.</summary>
    public static SequenceLayoutOptions Default { get; } = new(string.Empty, []);
}
