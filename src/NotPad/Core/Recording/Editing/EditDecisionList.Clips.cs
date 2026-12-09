namespace NotPad.Core.Recording.Editing;

/// <summary>What an added clip was made from.</summary>
internal enum ClipKind
{
    /// <summary>A video file or an MP4 from the note.</summary>
    Video,

    /// <summary>A NotPad recording (.nxrec) from the note.</summary>
    Recording,

    /// <summary>A still picture, shown for a few seconds.</summary>
    Picture,
}

/// <summary>
/// A clip added to the edit after the recording: another recording, video or picture, made into a stretch of the
/// working video (see <see cref="ClipReel"/>) that follows the recording and the clips added before it.
/// </summary>
/// <param name="Id">Which one it is, whatever else has changed.</param>
/// <param name="Name">What the editor calls it: the file or tile's name.</param>
/// <param name="Segment">The file name of its stretch of the working video, in the edit's work folder.</param>
/// <param name="Kind">What it was made from.</param>
/// <param name="Range">Where it is in source time: after the recording and every clip added before it.</param>
internal sealed record AddedClip(Guid Id, string Name, string Segment, ClipKind Kind, TimeRange Range);

/// <summary>Clips: other recordings, videos and pictures added after the recording, each a stretch of source time.</summary>
/// <remarks>
/// The source of an edit with clips is the recording followed by every clip, end to end, in the order added: source
/// time simply goes on past the recording's end. A clip is added as its own part (split from what comes before) and
/// plays last; moving it is moving a part. Taking a clip away takes its stretch out of source time altogether, moving
/// everything after it back, so nothing of it is left behind: no cut, no split, no caption on it.
/// </remarks>
internal sealed partial class EditDecisionList
{
    /// <summary>The clips added after the recording, in source order; empty for an edit of the recording alone.</summary>
    public IReadOnlyList<AddedClip> Clips { get; }

    /// <summary>How long the recording itself is: where the first added clip starts.</summary>
    public long RecordingDurationMs => Clips.Count == 0 ? SourceDurationMs : Clips[0].Range.StartMs;

    /// <summary>
    /// <paramref name="runs"/> broken where a clip starts, so each clip is a run of its own: a join the result passes
    /// through, where a transition can go, even with nothing cut between the clip and what comes before it.
    /// </summary>
    private static IReadOnlyList<TimeRange> BreakAtClips(IReadOnlyList<TimeRange> runs, IReadOnlyList<AddedClip> clips)
    {
        if (clips.Count == 0)
        {
            return runs;
        }

        List<TimeRange> broken = [];
        foreach (var run in runs)
        {
            var start = run.StartMs;
            foreach (var clip in clips)
            {
                if (clip.Range.StartMs > start && clip.Range.StartMs < run.EndMs)
                {
                    broken.Add(new TimeRange(start, clip.Range.StartMs));
                    start = clip.Range.StartMs;
                }
            }

            broken.Add(new TimeRange(start, run.EndMs));
        }

        return broken;
    }

    /// <summary>The added clip <paramref name="sourceMs"/> is in, or null in the recording itself.</summary>
    public AddedClip? ClipAt(long sourceMs)
    {
        foreach (var clip in Clips)
        {
            if (clip.Range.Contains(sourceMs))
            {
                return clip;
            }
        }

        return null;
    }

    /// <summary>Words spoken over the video, in the order they start in the result.</summary>
    public IReadOnlyList<VoiceOver> Voices { get; }

    /// <summary>Adds <paramref name="voice"/>, or puts it in place of the one with its id; it may start anywhere in the result.</summary>
    public EditDecisionList WithVoice(VoiceOver voice) => new(
        SourceDurationMs, [.. Kept], SplitPoints, [.. Muted], Looks, SpedUp, Sound, Volumes, PartFades, Transitions, IsReordered ? PartOrder : null, Music, Clips,
        [.. Voices.Where(other => other.Id != voice.Id), voice with { AtResultMs = Math.Max(0, voice.AtResultMs) }], Silenced, Markers);

    /// <summary>Takes the voice-over <paramref name="id"/> away; an id that is none changes nothing.</summary>
    public EditDecisionList WithoutVoice(Guid id) => Voices.All(voice => voice.Id != id) ? this : new(
        SourceDurationMs, [.. Kept], SplitPoints, [.. Muted], Looks, SpedUp, Sound, Volumes, PartFades, Transitions, IsReordered ? PartOrder : null, Music, Clips,
        [.. Voices.Where(voice => voice.Id != id)], Silenced, Markers);

    /// <summary>
    /// Adds a clip <paramref name="lengthMs"/> long after everything else in source time, kept whole as a part of its
    /// own, playing last.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The length is not positive.</exception>
    public EditDecisionList WithClip(Guid id, string name, string segment, ClipKind kind, long lengthMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(lengthMs);
        var start = SourceDurationMs;
        var range = new TimeRange(start, start + lengthMs);
        List<AddedClip> clips = [.. Clips, new AddedClip(id, name, segment, kind, range)];

        // The order is kept as it is with the clip last: moved parts stay moved, and the clip plays after all of them.
        var order = IsReordered ? [.. PartOrder, range] : (IEnumerable<TimeRange>?)null;
        return new EditDecisionList(
            range.EndMs,
            [.. Kept, range],
            [.. SplitPoints, start],
            [.. Muted],
            Looks,
            SpedUp,
            Sound,
            Volumes,
            PartFades,
            Transitions,
            order,
            Music,
            clips,
            Voices,
            Silenced,
            Markers);
    }

    /// <summary>
    /// Takes the clip <paramref name="id"/> away: its stretch leaves source time, everything after it moves back by its
    /// length, and whatever was on it (cuts, speed, fades, aims) goes with it. The Text and Effects items are timeline
    /// items and stay where they are, as they do over any clip deleted in CapCut. An id that is no clip changes nothing.
    /// </summary>
    public EditDecisionList WithoutClip(Guid id)
    {
        var removed = Clips.FirstOrDefault(clip => clip.Id == id);
        if (removed == null)
        {
            return this;
        }

        var (start, end) = (removed.Range.StartMs, removed.Range.EndMs);
        var length = end - start;
        long Point(long ms) => ms <= start ? ms : ms >= end ? ms - length : start;
        TimeRange? Span(TimeRange range)
        {
            var mapped = new TimeRange(Point(range.StartMs), Point(range.EndMs));
            return mapped.LengthMs > 0 ? mapped : null;
        }

        IEnumerable<TimeRange> Spans(IEnumerable<TimeRange> ranges) => ranges.Select(Span).OfType<TimeRange>();
        bool Outside(long ms) => ms < start || ms >= end;

        // A split, fade or transition at the clip's start belongs to the clip, as does one inside it.
        var kept = Spans(Kept).ToList();
        if (kept.Count == 0)
        {
            throw new RecordingEditException(NOTHING_LEFT_MESSAGE);
        }

        List<AddedClip> clips = [];
        foreach (var clip in Clips.Where(clip => clip.Id != id))
        {
            clips.Add(clip.Range.StartMs >= end ? clip with { Range = new TimeRange(clip.Range.StartMs - length, clip.Range.EndMs - length) } : clip);
        }

        return new EditDecisionList(
            SourceDurationMs - length,
            kept,
            SplitPoints.Where(Outside).Select(Point),
            [.. Spans(Muted)],
            Looks.RetimedAims(Span),
            SpedUp.Select(speed => Span(speed.Range) is { } range ? speed with { Range = range } : (SpeedRange?)null).OfType<SpeedRange>(),
            Sound,
            Volumes.Select(volume => Span(volume.Range) is { } range ? volume with { Range = range } : (VolumeRange?)null).OfType<VolumeRange>(),
            PartFades.Where(fade => fade.Edge == FadeEdge.In ? Outside(fade.EdgeMs) : fade.EdgeMs <= start || fade.EdgeMs > end)
                .Select(fade => fade with { EdgeMs = Point(fade.EdgeMs) }),
            Transitions.Where(transition => Outside(transition.AtMs)).Select(transition => transition with { AtMs = Point(transition.AtMs) }),
            IsReordered ? Spans(PartOrder).ToList() : null,
            Music,
            clips,
            Voices,
            Silenced,
            Markers.Where(marker => Outside(marker.AtMs)).Select(marker => marker with { AtMs = Point(marker.AtMs) }));
    }

    /// <summary>
    /// An edit put back together from what it was made of, as a saved project holds it: every part checked and
    /// normalised as any edit is.
    /// </summary>
    /// <exception cref="RecordingEditException">Nothing is kept.</exception>
    internal static EditDecisionList FromParts(EditParts parts)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(parts.SourceDurationMs);
        var restored = new EditDecisionList(
            parts.SourceDurationMs,
            [.. parts.Kept],
            parts.SplitPoints,
            [.. parts.Muted],
            parts.Looks,
            parts.SpedUp,
            parts.Sound,
            parts.Volumes,
            parts.PartFades,
            parts.Transitions,
            parts.PartOrder.Count > 0 ? parts.PartOrder : null,
            parts.Music,
            [.. parts.Clips.OrderBy(clip => clip.Range.StartMs)],
            parts.Voices,
            parts.Silenced,
            parts.Markers);
        return restored.Kept.Count == 0 ? throw new RecordingEditException(NOTHING_LEFT_MESSAGE) : restored;
    }

    /// <summary>
    /// An edit kept by an older NotPad, whose captions, hidden areas, marks and close-ups were in source time: put back
    /// together as it was kept, then each of those moved to where it played on that edit's timeline
    /// (<see cref="PictureLooks.InTimelineTime"/>), so it looks exactly as it did.
    /// </summary>
    /// <exception cref="RecordingEditException">Nothing is kept.</exception>
    internal static EditDecisionList FromSourceTimeParts(EditParts parts)
    {
        var restored = FromParts(parts);
        return restored.WithLooks(restored.Looks.InTimelineTime(restored));
    }

    /// <summary>What this edit is made of, for saving it as a project; <see cref="FromParts"/> makes it again.</summary>
    internal EditParts ToParts() => new(
        SourceDurationMs,
        Kept,
        SplitPoints,
        Muted,
        Looks,
        SpedUp,
        Sound,
        Volumes,
        PartFades,
        Transitions,
        IsReordered ? PartOrder : [],
        Music,
        Clips,
        Voices,
        Silenced,
        Markers);
}

/// <summary>Everything an edit is made of, as plain data: what a project file keeps.</summary>
internal sealed record EditParts(
    long SourceDurationMs,
    IReadOnlyList<TimeRange> Kept,
    IReadOnlyList<long> SplitPoints,
    IReadOnlyList<TimeRange> Muted,
    PictureLooks Looks,
    IReadOnlyList<SpeedRange> SpedUp,
    SoundCleanup Sound,
    IReadOnlyList<VolumeRange> Volumes,
    IReadOnlyList<PartSoundFade> PartFades,
    IReadOnlyList<JoinTransition> Transitions,
    IReadOnlyList<TimeRange> PartOrder,
    BackgroundMusic? Music,
    IReadOnlyList<AddedClip> Clips,
    IReadOnlyList<VoiceOver> Voices,
    SequenceTrack Silenced = SequenceTrack.None,
    IReadOnlyList<TimelineMarker>? Markers = null);
