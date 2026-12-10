namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Which parts of a recording are kept, in source time: the whole edit as data, so undo is a stack of these and
/// saving is a pure function of one.
/// </summary>
/// <remarks>
/// Immutable: every operation returns a new list. The kept ranges are always sorted, non-overlapping, never touching
/// (touching ranges are merged) and inside the source. An operation that would keep nothing throws instead of
/// returning an empty list, so an editor never holds an edit with nothing in it.
/// <para>
/// Split points divide a kept range into <see cref="Segments"/> the editor can select and remove one at a time. They
/// change nothing that is saved or played (only <see cref="Kept"/> does) until a transition is put on one. A split point is always strictly inside a
/// kept range; one an operation leaves on an edge or in a cut is dropped.
/// </para>
/// <para>
/// Muted ranges silence the sound there in the result while the picture stays. They are kept in source time,
/// sorted, merged and inside the source, and survive cuts and restores unchanged: a muted stretch that is cut simply
/// plays no part, and comes back muted if it is restored.
/// </para>
/// </remarks>
internal sealed partial class EditDecisionList
{
    /// <summary>Shortest result a save will produce; anything shorter is refused rather than writing a blink.</summary>
    public const long MIN_RESULT_MS = 250;

    internal const string NOTHING_LEFT_MESSAGE = "That would cut the whole recording.";
    internal const string NOTHING_TO_SAVE_MESSAGE = "Nothing is left to save.";
    internal const string TOO_SHORT_MESSAGE = "The result would be shorter than a quarter of a second.";
    internal const string SPLIT_IN_CUT_MESSAGE = "The playhead is on a part that is cut: move it onto a kept part to split there.";

    private EditDecisionList(
        long sourceDurationMs,
        List<TimeRange> kept,
        IEnumerable<long>? splitPoints = null,
        List<TimeRange>? muted = null,
        PictureLooks? looks = null,
        IEnumerable<SpeedRange>? spedUp = null,
        SoundCleanup? sound = null,
        IEnumerable<VolumeRange>? volumes = null,
        IEnumerable<PartSoundFade>? partFades = null,
        IEnumerable<JoinTransition>? transitions = null,
        IEnumerable<TimeRange>? order = null,
        BackgroundMusic? music = null,
        IReadOnlyList<AddedClip>? clips = null,
        IReadOnlyList<VoiceOver>? voices = null,
        SequenceTrack silenced = SequenceTrack.None,
        IEnumerable<TimelineMarker>? markers = null)
    {
        Silenced = silenced;
        Markers = markers == null ? [] : NormaliseMarkers(markers, sourceDurationMs);
        Voices = voices == null ? [] : [.. voices.OrderBy(voice => voice.AtResultMs).ThenBy(voice => voice.Id)];
        SourceDurationMs = sourceDurationMs;
        Music = music;
        Clips = clips ?? [];
        Kept = Normalise(kept, sourceDurationMs);
        IsUnchanged = Kept.Count == 1 && Kept[0].StartMs == 0 && Kept[0].EndMs == sourceDurationMs;
        SplitPoints = KeepInside(splitPoints, Kept);
        Segments = Divide(Kept, SplitPoints);
        Muted = muted == null ? [] : Normalise(muted, sourceDurationMs);
        Looks = looks ?? PictureLooks.None;
        SpedUp = spedUp == null ? [] : NormaliseSpeeds(spedUp, sourceDurationMs);
        PlayedSpeeds = SpedUp.Any(speed => speed.Ramp) ? [.. SpedUp.SelectMany(speed => speed.Steps())] : SpedUp;
        Sound = sound ?? SoundCleanup.None;
        Volumes = volumes == null ? [] : NormaliseVolumes(volumes, sourceDurationMs);
        PartFades = partFades == null ? [] : NormaliseFades(partFades, Segments);
        PartOrder = order == null ? Segments : NormaliseOrder(order, Segments);
        IsReordered = !PartOrder.SequenceEqual(Segments);
        var played = BreakAtClips(IsReordered ? Merge(PartOrder) : Kept, Clips);
        JoinPoints = JoinsOf(played, SplitPoints);

        // A split point is a join too, but the result only breaks there once a transition is put on it, so a plain split
        // still changes nothing that is saved or played.
        List<JoinTransition> asked = transitions == null ? [] : [.. transitions];
        var atSplits = SplitPoints.Where(point => asked.Any(transition => transition.AtMs == point)).ToList();
        Transitions = asked.Count == 0 ? [] : NormaliseTransitions(asked, BreakAt(played, atSplits), PlayedSpeeds);
        Runs = BreakAt(played, [.. atSplits.Where(point => Transitions.Any(transition => transition.AtMs == point))]);
        Pieces = CutIntoPieces(Runs, PlayedSpeeds, Transitions);
        VideoDurationMs = Pieces.Count == 0 ? 0 : (long)Math.Round(Pieces[^1].ResultEndMs);

        // A caption running past the video's end makes the result longer, black under it, as CapCut does for text; not
        // while the Text track is hidden, when nothing would show there. Effects stop at the video's end.
        ResultDurationMs = VideoDurationMs > 0 && !Silenced.HasFlag(SequenceTrack.Text) ? Math.Max(VideoDurationMs, Looks.TextEndMs) : VideoDurationMs;
    }

    public long SourceDurationMs { get; }

    public IReadOnlyList<TimeRange> Kept { get; }

    /// <summary>
    /// How long the result (the timeline, and what a save writes) is: the video (<see cref="VideoDurationMs"/>), or longer
    /// when a caption runs past its end, black under it there, as CapCut lengthens a project for text.
    /// </summary>
    public long ResultDurationMs { get; }

    /// <summary>How long the video itself plays: what is kept, the sped-up parts counting for less.</summary>
    public long VideoDurationMs { get; }

    /// <summary>How long the result runs on past the video's end, black under a caption; 0 for none.</summary>
    public long TailMs => ResultDurationMs - VideoDurationMs;

    /// <summary>Where the result plays faster, in source time: sorted, never overlapping, each at one speed.</summary>
    public IReadOnlyList<SpeedRange> SpedUp { get; }

    /// <summary>
    /// The speeds as they are played: <see cref="SpedUp"/> with every ramp laid out in its steps
    /// (<see cref="SpeedRange.Steps"/>), so a save, playback and the clock all glide through them alike.
    /// </summary>
    public IReadOnlyList<SpeedRange> PlayedSpeeds { get; }

    /// <summary>What a save does to clean the sound up.</summary>
    public SoundCleanup Sound { get; }

    /// <summary>Where the sound plays louder or quieter, in source time: sorted, never overlapping, none at 1.</summary>
    public IReadOnlyList<VolumeRange> Volumes { get; }

    /// <summary>The sound fades at the parts' edges: each at the start (in) or end (out) of a part, sorted.</summary>
    public IReadOnlyList<PartSoundFade> PartFades { get; }

    /// <summary>
    /// How the result passes from one kept range to the next, at the start of the range after each join; a join without
    /// one is a plain cut. Each overlaps the two sides by its length, so the result is that much shorter.
    /// </summary>
    public IReadOnlyList<JoinTransition> Transitions { get; }

    /// <summary>
    /// Where one part follows another in the result, in the order it plays them: the start of every run but the first,
    /// and every split point, each of which can take a transition.
    /// </summary>
    public IReadOnlyList<long> JoinPoints { get; }

    /// <summary>
    /// The parts (<see cref="Segments"/>) in the order the result plays them: the same as <see cref="Segments"/> until a
    /// part is moved.
    /// </summary>
    public IReadOnlyList<TimeRange> PartOrder { get; }

    /// <summary>True when a part has been moved, so the result plays the parts in another order than recorded.</summary>
    public bool IsReordered { get; }

    /// <summary>
    /// What the result plays, in order: the parts as <see cref="PartOrder"/> puts them, those that follow on in the
    /// recording run together. The same as <see cref="Kept"/> until a part is moved.
    /// </summary>
    public IReadOnlyList<TimeRange> Runs { get; }

    /// <summary>
    /// The kept ranges cut where their speed changes, each with where it starts in the result: what a save writes and
    /// playback plays, in order.
    /// </summary>
    public IReadOnlyList<KeptPiece> Pieces { get; }

    /// <summary>True when nothing has been removed; split points alone change nothing, and mutes are not removals.</summary>
    public bool IsUnchanged { get; }

    /// <summary>Where the sound is silenced in the result, in source time, sorted and merged.</summary>
    public IReadOnlyList<TimeRange> Muted { get; }

    /// <summary>What a save does to the picture: hidden areas, a crop, captions and fades.</summary>
    public PictureLooks Looks { get; }

    /// <summary>Music under the whole result, or null for none.</summary>
    public BackgroundMusic? Music { get; }

    /// <summary>True when a save would differ from the original: something removed, some sound muted, or the picture changed.</summary>
    public bool HasChanges =>
        !IsUnchanged || Muted.Count > 0 || !Looks.IsEmpty || SpedUp.Count > 0 || !Sound.IsEmpty || Volumes.Count > 0 || PartFades.Count > 0
        || Transitions.Count > 0 || IsReordered || Music != null || Clips.Count > 0 || Voices.Count > 0 || Looks.Aims.Count > 0
        || Silenced != SequenceTrack.None;

    /// <summary>Where kept ranges are divided, sorted; each strictly inside a kept range.</summary>
    public IReadOnlyList<long> SplitPoints { get; }

    /// <summary>The kept ranges divided at the split points: the parts the editor selects and removes one at a time.</summary>
    public IReadOnlyList<TimeRange> Segments { get; }

    /// <summary>What has been removed: the gaps before, between and after the kept ranges.</summary>
    public IReadOnlyList<TimeRange> Removed
    {
        get
        {
            List<TimeRange> removed = [];
            var previousEnd = 0L;
            foreach (var range in Kept)
            {
                if (range.StartMs > previousEnd)
                {
                    removed.Add(new TimeRange(previousEnd, range.StartMs));
                }

                previousEnd = range.EndMs;
            }

            if (previousEnd < SourceDurationMs)
            {
                removed.Add(new TimeRange(previousEnd, SourceDurationMs));
            }

            return removed;
        }
    }

    /// <summary>True when this and <paramref name="other"/> keep the same ranges with the same split points.</summary>
    public bool IsSameEdit(EditDecisionList other) =>
        ReferenceEquals(this, other)
        || (Kept.SequenceEqual(other.Kept) && SplitPoints.SequenceEqual(other.SplitPoints) && Muted.SequenceEqual(other.Muted)
            && Looks.IsSame(other.Looks) && SpedUp.SequenceEqual(other.SpedUp) && Sound == other.Sound
            && Volumes.SequenceEqual(other.Volumes) && PartFades.SequenceEqual(other.PartFades)
            && Transitions.SequenceEqual(other.Transitions) && PartOrder.SequenceEqual(other.PartOrder) && Music == other.Music
            && Clips.SequenceEqual(other.Clips) && Voices.SequenceEqual(other.Voices) && Silenced == other.Silenced
            && Markers.SequenceEqual(other.Markers));

    /// <summary>The whole recording, nothing removed.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The duration is not positive.</exception>
    public static EditDecisionList Whole(long sourceDurationMs)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sourceDurationMs);
        return new EditDecisionList(sourceDurationMs, [new TimeRange(0, sourceDurationMs)]);
    }

    /// <summary>Keeps only [startMs, endMs) of what is currently kept (trims both ends at once).</summary>
    /// <exception cref="RecordingEditException">Nothing kept lies inside the span.</exception>
    public EditDecisionList Trim(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        if (start == end)
        {
            return this;
        }

        List<TimeRange> kept = [];
        foreach (var range in Kept)
        {
            var from = Math.Max(range.StartMs, start);
            var to = Math.Min(range.EndMs, end);
            if (to > from)
            {
                kept.Add(new TimeRange(from, to));
            }
        }

        return WithKept(kept);
    }

    /// <summary>
    /// Moves the outer ends of what is kept to [startMs, endMs): inward trims, outward brings back what was trimmed.
    /// The cuts in between stay as they are. This is what dragging the timeline's end handles does.
    /// </summary>
    /// <exception cref="RecordingEditException">Nothing kept lies inside the span.</exception>
    public EditDecisionList Reframe(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return start == end ? this : WithKept(Reframe(Kept, start, end));
    }

    /// <summary>The ranges <see cref="Reframe(long, long)"/> would keep, for drawing a drag before it is applied.</summary>
    internal static List<TimeRange> Reframe(IReadOnlyList<TimeRange> kept, long startMs, long endMs)
    {
        List<TimeRange> reframed = [];
        foreach (var range in kept)
        {
            var from = Math.Max(range.StartMs, startMs);
            var to = Math.Min(range.EndMs, endMs);
            if (to > from)
            {
                reframed.Add(new TimeRange(from, to));
            }
        }

        // Only the outer ends grow: a start dragged into a cut further in stays trimmed to the next kept part.
        if (reframed.Count > 0 && startMs < kept[0].StartMs)
        {
            reframed[0] = new TimeRange(startMs, reframed[0].EndMs);
        }

        if (reframed.Count > 0 && endMs > kept[^1].EndMs)
        {
            reframed[^1] = new TimeRange(reframed[^1].StartMs, endMs);
        }

        return reframed;
    }

    /// <summary>Removes [startMs, endMs) from what is kept.</summary>
    /// <exception cref="RecordingEditException">The cut would remove everything that is left.</exception>
    public EditDecisionList Cut(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        if (start == end)
        {
            return this;
        }

        List<TimeRange> kept = [];
        foreach (var range in Kept)
        {
            if (range.EndMs <= start || range.StartMs >= end)
            {
                kept.Add(range);
                continue;
            }

            if (range.StartMs < start)
            {
                kept.Add(new TimeRange(range.StartMs, start));
            }

            if (range.EndMs > end)
            {
                kept.Add(new TimeRange(end, range.EndMs));
            }
        }

        return WithKept(kept);
    }

    /// <summary>
    /// Divides the kept range under <paramref name="sourceMs"/> there, making an edit point; a moment already on an edge
    /// or a split point changes nothing.
    /// </summary>
    /// <exception cref="RecordingEditException">The moment is in a part that is cut.</exception>
    public EditDecisionList Split(long sourceMs)
    {
        var range = Kept.FirstOrDefault(range => range.Contains(sourceMs));
        if (range.LengthMs == 0)
        {
            if (sourceMs >= 0 && sourceMs < SourceDurationMs)
            {
                throw new RecordingEditException(SPLIT_IN_CUT_MESSAGE);
            }

            return this;
        }

        return sourceMs == range.StartMs || SplitPoints.Contains(sourceMs)
            ? this
            : Copy(splitPoints: SplitPoints.Append(sourceMs));
    }

    /// <summary>
    /// Removes the split point at <paramref name="splitMs"/>, joining the two parts either side of it back into one; a
    /// moment that is not a split point changes nothing.
    /// </summary>
    public EditDecisionList Join(long splitMs) =>
        SplitPoints.Contains(splitMs)
            ? Copy(splitPoints: SplitPoints.Where(point => point != splitMs))
            : this;

    /// <summary>
    /// The split point nearest <paramref name="sourceMs"/> and no further than <paramref name="withinMs"/> from it, or
    /// null when there is none that close.
    /// </summary>
    public long? SplitPointNear(long sourceMs, long withinMs)
    {
        long? nearest = null;
        foreach (var point in SplitPoints)
        {
            var distance = Math.Abs(point - sourceMs);
            if (distance <= withinMs && (nearest == null || distance < Math.Abs(nearest.Value - sourceMs)))
            {
                nearest = point;
            }
        }

        return nearest;
    }

    /// <summary>
    /// Brings back [startMs, endMs): a part removed before is kept again, joining the parts either side. To grow one part
    /// over removed footage next to it, keeping the parts apart and in their order, see <see cref="Extend"/>.
    /// </summary>
    public EditDecisionList Restore(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return start == end ? this : WithKept([.. Kept, new TimeRange(start, end)]);
    }

    /// <summary>
    /// Grows <paramref name="part"/> over [startMs, endMs), removed footage next to it, as a trim dragged outward does:
    /// it keeps its place among the parts, and a part it grows up to stays a part of its own. A range that is not a part,
    /// or a stretch not next to it, changes nothing.
    /// </summary>
    public EditDecisionList Extend(TimeRange part, long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        if (start == end || PlaceOf(part) < 0 || (end != part.StartMs && start != part.EndMs))
        {
            return this;
        }

        TimeRange grown = new(Math.Min(start, part.StartMs), Math.Max(end, part.EndMs));
        var farEdge = start == part.EndMs ? end : start;
        return Copy(
            kept: [.. Kept, new TimeRange(start, end)],
            splitPoints: [.. SplitPoints, farEdge],
            order: IsReordered ? [.. PartOrder.Select(other => other == part ? grown : other)] : null);
    }

    /// <summary>Silences the sound over [startMs, endMs) in the result; the picture there stays.</summary>
    public EditDecisionList Mute(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return start == end ? this : Copy(muted: [.. Muted, new TimeRange(start, end)]);
    }

    /// <summary>Brings the sound back over [startMs, endMs): the muted ranges lose whatever of them lies inside it.</summary>
    public EditDecisionList Unmute(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return start == end ? this : Copy(muted: Subtract(Muted, start, end));
    }

    /// <summary>The muted range containing <paramref name="sourceMs"/>, or null where the sound plays.</summary>
    public TimeRange? MutedRangeAt(long sourceMs)
    {
        foreach (var range in Muted)
        {
            if (range.Contains(sourceMs))
            {
                return range;
            }
        }

        return null;
    }

    /// <summary>True when every moment of [startMs, endMs) is muted.</summary>
    public bool IsMuted(long startMs, long endMs)
    {
        var (start, end) = Order(startMs, endMs);
        return end > start && Muted.Any(range => range.StartMs <= start && range.EndMs >= end);
    }

    /// <summary>
    /// The muted stretches as they fall in the result: each kept part's muted share, moved to result time. A muted
    /// stretch running over a cut becomes one stretch on either side of the join, which meet.
    /// </summary>
    public IReadOnlyList<TimeRange> MutedInResult()
    {
        List<TimeRange> result = [];
        foreach (var muted in Muted)
        {
            result.AddRange(InResult(muted));
        }

        return Normalise(result, ResultDurationMs);
    }

    /// <summary>
    /// Where <paramref name="source"/> (a span of source time) falls in the result: its kept share, in result time,
    /// sorted and merged. Empty when all of it is cut.
    /// </summary>
    public IReadOnlyList<TimeRange> InResult(TimeRange source)
    {
        List<TimeRange> result = [];
        foreach (var piece in Pieces)
        {
            var from = Math.Max(piece.Source.StartMs, source.StartMs);
            var to = Math.Min(piece.Source.EndMs, source.EndMs);
            if (to > from)
            {
                result.Add(new TimeRange((long)Math.Round(piece.ToResult(from)), (long)Math.Round(piece.ToResult(to))));
            }
        }

        return Normalise(result, ResultDurationMs);
    }

    /// <summary>The same cuts, splits and mutes with <paramref name="looks"/> done to the picture.</summary>
    public EditDecisionList WithLooks(PictureLooks looks) => Copy(looks: looks);

    /// <summary>The same edit with <paramref name="sound"/> done to the sound when saved.</summary>
    public EditDecisionList WithSound(SoundCleanup sound) => Copy(sound: sound);

    /// <summary>
    /// Plays the sound over [startMs, endMs) at <paramref name="gain"/> (1 as recorded); whatever volume it had there
    /// before gives way.
    /// </summary>
    public EditDecisionList SetVolume(long startMs, long endMs, double gain)
    {
        var (start, end) = Order(startMs, endMs);
        if (start == end)
        {
            return this;
        }

        List<VolumeRange> volumes = [];
        foreach (var volume in Volumes)
        {
            volumes.AddRange(Subtract([volume.Range], start, end).Select(range => volume with { Range = range }));
        }

        volumes.Add(new VolumeRange(new TimeRange(start, end), gain));
        return Copy(volumes: volumes);
    }

    /// <summary>How loud <paramref name="sourceMs"/> plays: 1 as recorded.</summary>
    public double VolumeAt(long sourceMs)
    {
        foreach (var volume in Volumes)
        {
            if (volume.Range.Contains(sourceMs))
            {
                return volume.Gain;
            }
        }

        return 1;
    }

    /// <summary>
    /// Fades the sound in at the start of the part starting at <paramref name="edgeMs"/>, or out at the end of the part
    /// ending there, over <paramref name="lengthMs"/>; 0 takes the fade away. A moment inside a part fades that part.
    /// </summary>
    public EditDecisionList WithPartFade(long edgeMs, FadeEdge edge, long lengthMs) =>
        Copy(partFades: [.. PartFades.Where(fade => fade.EdgeMs != edgeMs || fade.Edge != edge), new PartSoundFade(edgeMs, edge, lengthMs)]);

    /// <summary>
    /// Passes into the kept range starting at <paramref name="atMs"/> with <paramref name="kind"/> over
    /// <paramref name="lengthMs"/>; <see cref="TransitionKind.None"/> makes it a plain cut again. A moment that is no
    /// join changes nothing.
    /// </summary>
    public EditDecisionList WithTransition(long atMs, TransitionKind kind, long lengthMs) =>
        Copy(transitions: [.. Transitions.Where(transition => transition.AtMs != atMs), new JoinTransition(atMs, kind, lengthMs)]);

    /// <summary>The same transition at every join.</summary>
    public EditDecisionList WithTransitionEverywhere(TransitionKind kind, long lengthMs) =>
        Copy(transitions: [.. JoinPoints.Select(atMs => new JoinTransition(atMs, kind, lengthMs))]);

    /// <summary>The transition into the kept range starting at <paramref name="atMs"/>, or null for a plain cut.</summary>
    public JoinTransition? TransitionAt(long atMs)
    {
        foreach (var transition in Transitions)
        {
            if (transition.AtMs == atMs)
            {
                return transition;
            }
        }

        return null;
    }

    /// <summary>The sound fade at that edge of a part, or null.</summary>
    public PartSoundFade? PartFadeAt(long edgeMs, FadeEdge edge)
    {
        foreach (var fade in PartFades)
        {
            if (fade.EdgeMs == edgeMs && fade.Edge == edge)
            {
                return fade;
            }
        }

        return null;
    }

    /// <summary>
    /// Plays [startMs, endMs) <paramref name="factor"/> times as fast (below 1, slow motion); whatever speed it had before
    /// gives way. A factor of 1 plays it as recorded again. <paramref name="ramp"/> glides into and out of the speed.
    /// </summary>
    /// <exception cref="RecordingEditException">The factor is not 1 or one of <see cref="SpeedRange.Factors"/>.</exception>
    public EditDecisionList SpeedUp(long startMs, long endMs, double factor, bool ramp = false)
    {
        if (factor != 1 && !SpeedRange.IsOffered(factor))
        {
            throw new RecordingEditException(SpeedRange.NOT_A_FACTOR_MESSAGE);
        }

        var (start, end) = Order(startMs, endMs);
        if (start == end)
        {
            return this;
        }

        List<SpeedRange> speeds = [];
        foreach (var speed in SpedUp)
        {
            speeds.AddRange(Subtract([speed.Range], start, end).Select(range => speed with { Range = range }));
        }

        if (factor != 1)
        {
            speeds.Add(new SpeedRange(new TimeRange(start, end), factor, ramp));
        }

        return Copy(spedUp: speeds);
    }

    /// <summary>
    /// Eases into and out of every speed change touching [startMs, endMs), or stops easing them: each keeps its own speed
    /// and stretch, only <see cref="SpeedRange.Ramp"/> changes. Parts at normal speed are left as they are.
    /// </summary>
    public EditDecisionList WithSpeedRamp(long startMs, long endMs, bool ramp)
    {
        var (start, end) = Order(startMs, endMs);
        if (start == end || !SpedUp.Any(speed => speed.Ramp != ramp && speed.Range.StartMs < end && start < speed.Range.EndMs))
        {
            return this;
        }

        return Copy(spedUp: [.. SpedUp.Select(speed => speed.Range.StartMs < end && start < speed.Range.EndMs ? speed with { Ramp = ramp } : speed)]);
    }

    /// <summary>Plays [startMs, endMs) as recorded again: the sped-up ranges lose whatever of them lies inside it.</summary>
    public EditDecisionList NormalSpeed(long startMs, long endMs) => SpeedUp(startMs, endMs, 1);

    /// <summary>How many times as fast <paramref name="sourceMs"/> plays: 1 where it plays as recorded, through a ramp's steps.</summary>
    public double SpeedAt(long sourceMs)
    {
        foreach (var speed in PlayedSpeeds)
        {
            if (speed.Range.Contains(sourceMs))
            {
                return speed.Factor;
            }
        }

        return 1;
    }

    /// <summary>Source time to edited (result) time; null when the source moment was cut or is past the end.</summary>
    public long? ToResultMs(long sourceMs)
    {
        foreach (var piece in Pieces)
        {
            if (piece.Source.Contains(sourceMs))
            {
                return (long)Math.Round(piece.ToResult(sourceMs));
            }
        }

        return null;
    }

    /// <summary>
    /// Where <paramref name="sourceMs"/> stands on the result's ruler: its own moment while it is played; a moment cut away,
    /// at the cut it went at (where the kept moment after it plays, else where the last one before it ends), so a marker
    /// on it can still be seen and reached. Null with nothing played.
    /// </summary>
    public long? ToResultMsAtCut(long sourceMs)
    {
        if (ToResultMs(sourceMs) is { } at)
        {
            return at;
        }

        if (NextKeptMs(sourceMs) is { } next && ToResultMs(next) is { } after)
        {
            return after;
        }

        KeptPiece? before = null;
        foreach (var piece in Pieces)
        {
            if (piece.Source.EndMs <= sourceMs && (before is not { } last || piece.Source.EndMs >= last.Source.EndMs))
            {
                before = piece;
            }
        }

        return before is { } ending ? (long)Math.Round(ending.ResultEndMs) : null;
    }

    /// <summary>
    /// Edited time to source time, clamped into the result; a moment part-way through a source millisecond (a slowed
    /// part) rounds down, to the moment whose frame is on screen.
    /// </summary>
    public long ToSourceMs(long resultMs)
    {
        var wanted = Math.Clamp(resultMs, 0, VideoDurationMs);
        foreach (var piece in Pieces)
        {
            if (wanted < piece.ResultEndMs)
            {
                var into = Math.Max(0, wanted - piece.ResultStartMs) * piece.Factor;
                return Math.Min(piece.Source.EndMs - 1, piece.Source.StartMs + (long)Math.Floor(into + 1e-9));
            }
        }

        return Runs[^1].EndMs;
    }

    /// <summary>The kept moment at or after <paramref name="sourceMs"/> (so playback skips a cut), or null past the end.</summary>
    public long? NextKeptMs(long sourceMs)
    {
        foreach (var range in Kept)
        {
            if (range.Contains(sourceMs))
            {
                return sourceMs;
            }

            if (sourceMs < range.StartMs)
            {
                return range.StartMs;
            }
        }

        return null;
    }

    /// <summary>
    /// Where playing goes on from, the clock having moved from <paramref name="fromMs"/> to <paramref name="elapsedMs"/>
    /// in source time: still in the same run, the clock; past its end, the start of the run the result plays next. Null
    /// once the last run has played. From a cut, the next kept moment.
    /// </summary>
    public long? NextPlayedMs(long fromMs, long elapsedMs)
    {
        var index = RunIndexAt(fromMs);
        if (index < 0)
        {
            return NextKeptMs(elapsedMs) is { } next ? NextPlayedMs(next, next) : null;
        }

        var run = Runs[index];
        if (elapsedMs >= run.StartMs && elapsedMs < run.EndMs)
        {
            return elapsedMs;
        }

        return index + 1 < Runs.Count ? Runs[index + 1].StartMs : null;
    }

    /// <summary>Which of <see cref="Runs"/> <paramref name="sourceMs"/> is in, or -1 in a cut.</summary>
    public int RunIndexAt(long sourceMs)
    {
        for (var index = 0; index < Runs.Count; index++)
        {
            if (Runs[index].Contains(sourceMs))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>Where <paramref name="part"/> plays among the parts: 0 first, -1 when it is not a part.</summary>
    public int PlaceOf(TimeRange part)
    {
        for (var index = 0; index < PartOrder.Count; index++)
        {
            if (PartOrder[index] == part)
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>
    /// Plays <paramref name="part"/> at place <paramref name="place"/> among the parts (0 first, clamped), the others
    /// keeping their order around it. A range that is not a part changes nothing.
    /// </summary>
    public EditDecisionList MovePart(TimeRange part, int place)
    {
        var from = PlaceOf(part);
        if (from < 0)
        {
            return this;
        }

        List<TimeRange> order = [.. PartOrder];
        order.RemoveAt(from);
        order.Insert(Math.Clamp(place, 0, order.Count), part);
        return Copy(order: order);
    }

    /// <summary>
    /// The parts that have been moved: those outside the longest run of parts still playing in their recorded order, in
    /// the order they play. Empty until a part is moved.
    /// </summary>
    public IReadOnlyList<TimeRange> MovedParts
    {
        get
        {
            if (!IsReordered)
            {
                return [];
            }

            // The longest increasing run of starts (patience sorting), traced back through each part's predecessor.
            var count = PartOrder.Count;
            var previous = new int[count];
            List<int> tails = [];
            for (var index = 0; index < count; index++)
            {
                var start = PartOrder[index].StartMs;
                var low = 0;
                var high = tails.Count;
                while (low < high)
                {
                    var middle = (low + high) / 2;
                    if (PartOrder[tails[middle]].StartMs < start)
                    {
                        low = middle + 1;
                    }
                    else
                    {
                        high = middle;
                    }
                }

                previous[index] = low > 0 ? tails[low - 1] : -1;
                if (low == tails.Count)
                {
                    tails.Add(index);
                }
                else
                {
                    tails[low] = index;
                }
            }

            HashSet<int> inOrder = [];
            for (var at = tails.Count > 0 ? tails[^1] : -1; at >= 0; at = previous[at])
            {
                inOrder.Add(at);
            }

            return [.. PartOrder.Where((_, index) => !inOrder.Contains(index))];
        }
    }

    /// <summary>
    /// Puts a moved <paramref name="part"/> back among the parts still in their recorded order, where it was recorded;
    /// the other moved parts stay where they are.
    /// </summary>
    public EditDecisionList PutBack(TimeRange part)
    {
        var moved = MovedParts;
        if (!moved.Contains(part))
        {
            return this;
        }

        List<TimeRange> order = [.. PartOrder.Where(other => other != part)];
        var before = order.FindIndex(other => !moved.Contains(other) && other.StartMs > part.StartMs);
        order.Insert(before < 0 ? order.Count : before, part);
        return Copy(order: order);
    }

    /// <summary>Plays the parts in the order they were recorded again.</summary>
    public EditDecisionList InRecordedOrder() => IsReordered ? new EditDecisionList(
        SourceDurationMs, [.. Kept], SplitPoints, [.. Muted], Looks, SpedUp, Sound, Volumes, PartFades, Transitions, music: Music, clips: Clips, voices: Voices, silenced: Silenced, markers: Markers) : this;

    /// <summary>The same edit with <paramref name="music"/> under the whole result; null takes the music away.</summary>
    public EditDecisionList WithMusic(BackgroundMusic? music) => new(
        SourceDurationMs, [.. Kept], SplitPoints, [.. Muted], Looks, SpedUp, Sound, Volumes, PartFades, Transitions, IsReordered ? PartOrder : null, music, Clips, Voices, Silenced, Markers);

    /// <summary>Why this list cannot be saved, in words for the user, or null when it can.</summary>
    public string? WhyNotSavable =>
        VideoDurationMs <= 0 ? NOTHING_TO_SAVE_MESSAGE
        : VideoDurationMs < MIN_RESULT_MS ? TOO_SHORT_MESSAGE
        : null;

    /// <summary>True when a save would produce something: see <see cref="WhyNotSavable"/> for the reason when not.</summary>
    public bool IsSavable => WhyNotSavable == null;

    private static List<TimeRange> Normalise(List<TimeRange> ranges, long sourceDurationMs)
    {
        List<TimeRange> merged = [];
        foreach (var range in ranges
            .Select(range => new TimeRange(Math.Clamp(range.StartMs, 0, sourceDurationMs), Math.Clamp(range.EndMs, 0, sourceDurationMs)))
            .Where(range => range.LengthMs > 0)
            .OrderBy(range => range.StartMs))
        {
            if (merged.Count > 0 && range.StartMs <= merged[^1].EndMs)
            {
                merged[^1] = new TimeRange(merged[^1].StartMs, Math.Max(merged[^1].EndMs, range.EndMs));
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    /// <summary>The split points that are strictly inside a kept range, sorted and without repeats.</summary>
    private static long[] KeepInside(IEnumerable<long>? points, IReadOnlyList<TimeRange> kept) =>
        points == null ? [] : [.. points.Distinct().Where(point => kept.Any(range => point > range.StartMs && point < range.EndMs)).Order()];

    private static List<TimeRange> Divide(IReadOnlyList<TimeRange> kept, IReadOnlyList<long> splitPoints)
    {
        List<TimeRange> segments = [];
        var next = 0;
        foreach (var range in kept)
        {
            var start = range.StartMs;
            while (next < splitPoints.Count && splitPoints[next] < range.EndMs)
            {
                segments.Add(new TimeRange(start, splitPoints[next]));
                start = splitPoints[next];
                next++;
            }

            segments.Add(new TimeRange(start, range.EndMs));
        }

        return segments;
    }

    /// <summary>What is left of <paramref name="ranges"/> once [start, end) is taken out of them.</summary>
    private static List<TimeRange> Subtract(IReadOnlyList<TimeRange> ranges, long start, long end)
    {
        List<TimeRange> left = [];
        foreach (var range in ranges)
        {
            if (range.EndMs <= start || range.StartMs >= end)
            {
                left.Add(range);
                continue;
            }

            if (range.StartMs < start)
            {
                left.Add(new TimeRange(range.StartMs, start));
            }

            if (range.EndMs > end)
            {
                left.Add(new TimeRange(end, range.EndMs));
            }
        }

        return left;
    }

    /// <summary>
    /// The parts in the order asked for, as far as they still are parts: a part matches the range asked for that it
    /// shares the most with, a part made since (split off, brought back) goes after the part before it in the recording,
    /// and parts matching the same range keep their recorded order.
    /// </summary>
    private static IReadOnlyList<TimeRange> NormaliseOrder(IEnumerable<TimeRange> order, IReadOnlyList<TimeRange> segments)
    {
        var wanted = order as IReadOnlyList<TimeRange> ?? [.. order];
        if (wanted.Count == 0)
        {
            return segments;
        }

        List<(TimeRange Part, int Place)> placed = [];
        var previous = -1;
        foreach (var segment in segments)
        {
            var place = previous;
            var most = 0L;
            for (var index = 0; index < wanted.Count; index++)
            {
                var shared = Math.Min(segment.EndMs, wanted[index].EndMs) - Math.Max(segment.StartMs, wanted[index].StartMs);
                if (shared > most)
                {
                    most = shared;
                    place = index;
                }
            }

            placed.Add((segment, place));
            previous = place;
        }

        return [.. placed.OrderBy(entry => entry.Place).ThenBy(entry => entry.Part.StartMs).Select(entry => entry.Part)];
    }

    /// <summary><paramref name="runs"/> with each cut in two at every one of <paramref name="points"/> strictly inside it.</summary>
    private static List<TimeRange> BreakAt(IReadOnlyList<TimeRange> runs, IReadOnlyList<long> points)
    {
        List<TimeRange> broken = [];
        foreach (var run in runs)
        {
            var start = run.StartMs;
            foreach (var point in points.Where(point => point > run.StartMs && point < run.EndMs).Order())
            {
                broken.Add(new TimeRange(start, point));
                start = point;
            }

            broken.Add(new TimeRange(start, run.EndMs));
        }

        return broken;
    }

    /// <summary>The start of every run but the first, with the split points inside each run, in the order they play.</summary>
    private static List<long> JoinsOf(IReadOnlyList<TimeRange> runs, IReadOnlyList<long> splitPoints)
    {
        List<long> joins = [];
        for (var index = 0; index < runs.Count; index++)
        {
            var run = runs[index];
            if (index > 0)
            {
                joins.Add(run.StartMs);
            }

            joins.AddRange(splitPoints.Where(point => point > run.StartMs && point < run.EndMs).Order());
        }

        return joins;
    }

    /// <summary>Ranges in order with those that follow on (one ends where the next starts) joined into one.</summary>
    private static List<TimeRange> Merge(IReadOnlyList<TimeRange> ranges)
    {
        List<TimeRange> merged = [];
        foreach (var range in ranges)
        {
            if (merged.Count > 0 && merged[^1].EndMs == range.StartMs)
            {
                merged[^1] = new TimeRange(merged[^1].StartMs, range.EndMs);
            }
            else
            {
                merged.Add(range);
            }
        }

        return merged;
    }

    private EditDecisionList WithKept(List<TimeRange> kept)
    {
        var next = Copy(kept: kept);
        if (next.Kept.Count == 0)
        {
            throw new RecordingEditException(NOTHING_LEFT_MESSAGE);
        }

        return next;
    }

    /// <summary>This edit with the parts named changed and the rest as they are.</summary>
    private EditDecisionList Copy(
        List<TimeRange>? kept = null,
        IEnumerable<long>? splitPoints = null,
        List<TimeRange>? muted = null,
        PictureLooks? looks = null,
        IEnumerable<SpeedRange>? spedUp = null,
        SoundCleanup? sound = null,
        IEnumerable<VolumeRange>? volumes = null,
        IEnumerable<PartSoundFade>? partFades = null,
        IEnumerable<JoinTransition>? transitions = null,
        IEnumerable<TimeRange>? order = null) =>
        new(
            SourceDurationMs,
            kept ?? [.. Kept],
            splitPoints ?? SplitPoints,
            muted ?? [.. Muted],
            looks ?? Looks,
            spedUp ?? SpedUp,
            sound ?? Sound,
            volumes ?? Volumes,
            partFades ?? PartFades,
            transitions ?? Transitions,
            order ?? (IsReordered ? PartOrder : null),
            Music,
            Clips,
            Voices,
            Silenced,
            Markers);

    /// <summary>
    /// The transitions still at a join, none of them plain cuts, each no longer than half the result's share of either
    /// side, so two never meet inside one kept range; the last asked for at a join wins.
    /// </summary>
    private static List<JoinTransition> NormaliseTransitions(
        IEnumerable<JoinTransition> transitions, IReadOnlyList<TimeRange> kept, IReadOnlyList<SpeedRange> speeds)
    {
        Dictionary<long, JoinTransition> byJoin = [];
        foreach (var transition in transitions)
        {
            var index = -1;
            for (var at = 1; at < kept.Count; at++)
            {
                if (kept[at].StartMs == transition.AtMs)
                {
                    index = at;
                    break;
                }
            }

            var room = index < 0 ? 0 : Math.Min(ResultLength(kept[index - 1], speeds), ResultLength(kept[index], speeds)) / 2;
            var length = Math.Min(room, Math.Clamp(transition.LengthMs, JoinTransition.MIN_MS, JoinTransition.MAX_MS));
            if (transition.Kind == TransitionKind.None || transition.LengthMs <= 0 || length < JoinTransition.MIN_MS)
            {
                byJoin.Remove(transition.AtMs);
                continue;
            }

            byJoin[transition.AtMs] = transition with { LengthMs = length };
        }

        return [.. byJoin.Values.OrderBy(transition => transition.AtMs)];
    }

    /// <summary>How long <paramref name="range"/> lasts in the result, its sped-up parts counting for less.</summary>
    private static long ResultLength(TimeRange range, IReadOnlyList<SpeedRange> speeds) =>
        (long)CutIntoPieces([range], speeds, []).Sum(piece => piece.ResultLengthMs);

    /// <summary>The volumes inside the source, sorted, without overlaps or any at 1; touching ranges at one gain are joined.</summary>
    private static List<VolumeRange> NormaliseVolumes(IEnumerable<VolumeRange> volumes, long sourceDurationMs)
    {
        List<VolumeRange> result = [];
        foreach (var volume in volumes
            .Select(volume => new VolumeRange(
                new TimeRange(Math.Clamp(volume.Range.StartMs, 0, sourceDurationMs), Math.Clamp(volume.Range.EndMs, 0, sourceDurationMs)),
                Math.Round(SoundShaping.Clamp(volume.Gain), 3)))
            .Where(volume => volume.Range.LengthMs > 0 && volume.Gain != 1)
            .OrderBy(volume => volume.Range.StartMs))
        {
            if (result.Count > 0 && volume.Range.StartMs < result[^1].Range.EndMs)
            {
                var start = result[^1].Range.EndMs;
                if (volume.Range.EndMs > start)
                {
                    result.Add(volume with { Range = new TimeRange(start, volume.Range.EndMs) });
                }
            }
            else if (result.Count > 0 && volume.Range.StartMs == result[^1].Range.EndMs && volume.Gain == result[^1].Gain)
            {
                result[^1] = result[^1] with { Range = new TimeRange(result[^1].Range.StartMs, volume.Range.EndMs) };
            }
            else
            {
                result.Add(volume);
            }
        }

        return result;
    }

    /// <summary>
    /// The fades on the parts' edges, each within its part and the allowed lengths, the last asked for at an edge
    /// winning; a fade of no length is none. A fade whose edge moved (a part joined, trimmed or brought back) follows its
    /// part: a fade in goes to the start of the part it is now in (or the next one, from a cut), a fade out to the end.
    /// </summary>
    private static List<PartSoundFade> NormaliseFades(IEnumerable<PartSoundFade> fades, IReadOnlyList<TimeRange> segments)
    {
        Dictionary<(long, FadeEdge), PartSoundFade> byEdge = [];
        foreach (var fade in fades)
        {
            var part = PartOf(fade, segments);
            if (part is not { } found || fade.LengthMs <= 0)
            {
                byEdge.Remove((fade.EdgeMs, fade.Edge));
                continue;
            }

            var edgeMs = fade.Edge == FadeEdge.In ? found.StartMs : found.EndMs;
            var length = Math.Min(found.LengthMs, Math.Clamp(fade.LengthMs, SoundShaping.MIN_FADE_MS, SoundShaping.MAX_FADE_MS));
            byEdge[(edgeMs, fade.Edge)] = new PartSoundFade(edgeMs, fade.Edge, length);
        }

        return [.. byEdge.Values.OrderBy(fade => fade.EdgeMs).ThenBy(fade => fade.Edge)];
    }

    /// <summary>The part a fade belongs to now, or null when there is none it can follow to.</summary>
    private static TimeRange? PartOf(PartSoundFade fade, IReadOnlyList<TimeRange> segments)
    {
        if (fade.Edge == FadeEdge.In)
        {
            // The part it is in, else the next one after the cut it is in.
            foreach (var segment in segments)
            {
                if (segment.EndMs > fade.EdgeMs)
                {
                    return segment;
                }
            }

            return null;
        }

        // A fade out: the part ending at or around it, else the last one before the cut it is in.
        for (var index = segments.Count - 1; index >= 0; index--)
        {
            if (segments[index].StartMs < fade.EdgeMs)
            {
                return segments[index];
            }
        }

        return null;
    }

    /// <summary>The speeds inside the source, sorted, without overlaps; touching ranges at one speed are joined.</summary>
    private static List<SpeedRange> NormaliseSpeeds(IEnumerable<SpeedRange> speeds, long sourceDurationMs)
    {
        List<SpeedRange> result = [];
        foreach (var speed in speeds
            .Where(speed => speed.Factor > 0 && speed.Factor != 1)
            .Select(speed => speed with
            {
                Range = new TimeRange(Math.Clamp(speed.Range.StartMs, 0, sourceDurationMs), Math.Clamp(speed.Range.EndMs, 0, sourceDurationMs))
            })
            .Where(speed => speed.Range.LengthMs > 0)
            .OrderBy(speed => speed.Range.StartMs))
        {
            if (result.Count > 0 && speed.Range.StartMs < result[^1].Range.EndMs)
            {
                // Overlapping (SpeedUp never makes these): the later one starts where the earlier ends.
                var start = result[^1].Range.EndMs;
                if (speed.Range.EndMs > start)
                {
                    result.Add(speed with { Range = new TimeRange(start, speed.Range.EndMs) });
                }
            }
            else if (result.Count > 0 && speed.Range.StartMs == result[^1].Range.EndMs && speed.Factor == result[^1].Factor && speed.Ramp == result[^1].Ramp)
            {
                result[^1] = result[^1] with { Range = new TimeRange(result[^1].Range.StartMs, speed.Range.EndMs) };
            }
            else
            {
                result.Add(speed);
            }
        }

        return result;
    }

    /// <summary>The kept ranges cut at every edge of a sped-up range, each piece with its speed and place in the result.</summary>
    private static List<KeptPiece> CutIntoPieces(IReadOnlyList<TimeRange> kept, IReadOnlyList<SpeedRange> speeds, IReadOnlyList<JoinTransition> transitions)
    {
        List<KeptPiece> pieces = [];
        double resultMs = 0;
        foreach (var range in kept)
        {
            // A transition overlaps the two sides: this range starts that much before the last one ends.
            foreach (var transition in transitions)
            {
                if (transition.AtMs == range.StartMs)
                {
                    resultMs -= transition.LengthMs;
                }
            }

            var at = range.StartMs;
            while (at < range.EndMs)
            {
                var factor = 1d;
                var next = range.EndMs;
                foreach (var speed in speeds)
                {
                    if (speed.Range.Contains(at))
                    {
                        factor = speed.Factor;
                        next = Math.Min(next, speed.Range.EndMs);
                        break;
                    }

                    if (speed.Range.StartMs > at)
                    {
                        next = Math.Min(next, speed.Range.StartMs);
                        break;
                    }
                }

                KeptPiece piece = new(new TimeRange(at, next), factor, resultMs);
                pieces.Add(piece);
                resultMs = piece.ResultEndMs;
                at = next;
            }
        }

        return pieces;
    }

    private (long Start, long End) Order(long startMs, long endMs)
    {
        var start = Math.Clamp(startMs, 0, SourceDurationMs);
        var end = Math.Clamp(endMs, 0, SourceDurationMs);
        return start <= end ? (start, end) : (end, start);
    }
}
