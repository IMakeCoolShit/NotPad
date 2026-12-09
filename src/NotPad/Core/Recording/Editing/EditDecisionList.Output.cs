namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Tracks hidden or muted, and markers: what the timeline's track headers and ruler keep in the edit. A hidden or muted
/// track is left out of the preview and the save alike, both of which play <see cref="ForOutput"/>; markers change
/// nothing that is played or saved.
/// </summary>
internal sealed partial class EditDecisionList
{
    /// <summary>The tracks hidden or muted; their clips stay in the edit, ready to be shown or heard again.</summary>
    public SequenceTrack Silenced { get; }

    /// <summary>The markers on the ruler, in source time, sorted; each inside the source.</summary>
    public IReadOnlyList<TimelineMarker> Markers { get; }

    /// <summary>The same edit with <paramref name="silenced"/> hidden or muted, and nothing else.</summary>
    public EditDecisionList WithSilenced(SequenceTrack silenced) => silenced == Silenced ? this : Rebuilt(silenced, Markers);

    /// <summary>Adds <paramref name="marker"/>, or puts it in place of the one with its id.</summary>
    public EditDecisionList WithMarker(TimelineMarker marker) =>
        Rebuilt(Silenced, [.. Markers.Where(other => other.Id != marker.Id), marker]);

    /// <summary>Takes the marker <paramref name="id"/> away; an id that is none changes nothing.</summary>
    public EditDecisionList WithoutMarker(Guid id) =>
        Markers.All(marker => marker.Id != id) ? this : Rebuilt(Silenced, [.. Markers.Where(marker => marker.Id != id)]);

    /// <summary>
    /// What is played and saved: this edit with the hidden and muted tracks left out (captions and cards for Text;
    /// hidden areas, arrows, boxes and close-ups for Effects; the recording's sound muted throughout; no music; no
    /// voice-overs), and no markers. This edit itself when nothing is hidden or muted.
    /// </summary>
    public EditDecisionList ForOutput()
    {
        if (Silenced == SequenceTrack.None)
        {
            return this;
        }

        var looks = Looks.Without(text: Silenced.HasFlag(SequenceTrack.Text), effects: Silenced.HasFlag(SequenceTrack.Effects));
        List<TimeRange> muted = Silenced.HasFlag(SequenceTrack.RecordingSound) ? [new TimeRange(0, SourceDurationMs)] : [.. Muted];
        return new EditDecisionList(
            SourceDurationMs,
            [.. Kept],
            SplitPoints,
            muted,
            looks,
            SpedUp,
            Sound,
            Volumes,
            PartFades,
            Transitions,
            IsReordered ? PartOrder : null,
            Silenced.HasFlag(SequenceTrack.Music) ? null : Music,
            Clips,
            Silenced.HasFlag(SequenceTrack.Voice) ? [] : Voices);
    }

    private EditDecisionList Rebuilt(SequenceTrack silenced, IEnumerable<TimelineMarker> markers) => new(
        SourceDurationMs, [.. Kept], SplitPoints, [.. Muted], Looks, SpedUp, Sound, Volumes, PartFades, Transitions, IsReordered ? PartOrder : null, Music, Clips,
        Voices, silenced, markers);

    /// <summary>The markers inside the source, in time order; one past its end is left at the end.</summary>
    private static List<TimelineMarker> NormaliseMarkers(IEnumerable<TimelineMarker> markers, long sourceDurationMs) =>
        [.. markers
            .Select(marker => marker with { AtMs = Math.Clamp(marker.AtMs, 0, sourceDurationMs) })
            .GroupBy(marker => marker.Id)
            .Select(group => group.Last())
            .OrderBy(marker => marker.AtMs)
            .ThenBy(marker => marker.Id)];
}
