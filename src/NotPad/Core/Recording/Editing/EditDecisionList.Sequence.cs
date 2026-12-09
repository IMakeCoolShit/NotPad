namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Questions the editor's timeline asks of an edit in result time: where each part plays, what source a stretch of the
/// result shows, what was removed next to a part, and where the voice-overs go when the picture under them moves.
/// </summary>
/// <remarks>
/// Pure queries: nothing here changes what is kept, saved or played. <see cref="Pieces"/> are cut where the speed
/// changes and per run, and a run can hold several parts that follow on in the recording, so the parts' pieces are the
/// same pieces cut again at the part edges with the same arithmetic.
/// </remarks>
internal sealed partial class EditDecisionList
{
    private IReadOnlyList<(TimeRange Part, IReadOnlyList<KeptPiece> Pieces)>? _partPieces;

    /// <summary>
    /// Every part in the order the result plays it (<see cref="PartOrder"/>), with the pieces that play it: the
    /// <see cref="Pieces"/> cut at the part's edges, each still placed in the result. Worked out once per edit.
    /// </summary>
    public IReadOnlyList<(TimeRange Part, IReadOnlyList<KeptPiece> Pieces)> PartPieces() => _partPieces ??= CutPiecesAtParts();

    /// <summary>Where <paramref name="part"/> plays in the result, from its first piece's start to its last's end; null for no part.</summary>
    public TimeRange? ResultRangeOfPart(TimeRange part)
    {
        foreach (var (found, pieces) in PartPieces())
        {
            if (found == part && pieces.Count > 0)
            {
                return new TimeRange((long)Math.Round(pieces.Min(piece => piece.ResultStartMs)), (long)Math.Round(pieces.Max(piece => piece.ResultEndMs)));
            }
        }

        return null;
    }

    /// <summary>
    /// What source <paramref name="result"/> (a span of result time) shows, in the order it plays: one range for each
    /// stretch that follows on in the recording, so a span over a cut or a moved part gives several. The inverse of
    /// <see cref="InResult"/>.
    /// </summary>
    public IReadOnlyList<TimeRange> SourceRangesOf(TimeRange result)
    {
        List<TimeRange> source = [];
        foreach (var piece in Pieces)
        {
            var from = Math.Max(piece.ResultStartMs, result.StartMs);
            var to = Math.Min(piece.ResultEndMs, result.EndMs);
            if (to <= from)
            {
                continue;
            }

            var start = Math.Clamp(piece.Source.StartMs + (long)Math.Round((from - piece.ResultStartMs) * piece.Factor), piece.Source.StartMs, piece.Source.EndMs);
            var end = Math.Clamp(piece.Source.StartMs + (long)Math.Round((to - piece.ResultStartMs) * piece.Factor), piece.Source.StartMs, piece.Source.EndMs);
            if (end <= start)
            {
                continue;
            }

            if (source.Count > 0 && source[^1].EndMs == start)
            {
                source[^1] = new TimeRange(source[^1].StartMs, end);
            }
            else
            {
                source.Add(new TimeRange(start, end));
            }
        }

        return source;
    }

    /// <summary>
    /// The removed stretch just before <paramref name="part"/> in the recording (or clip) it is from, which dragging its
    /// start outward brings back; null when nothing removed touches its start.
    /// </summary>
    public TimeRange? RemovedBefore(TimeRange part)
    {
        var media = MediaOf(part.StartMs);
        foreach (var removed in Removed)
        {
            if (removed.EndMs == part.StartMs)
            {
                var start = Math.Max(removed.StartMs, media.StartMs);
                return start < removed.EndMs ? new TimeRange(start, removed.EndMs) : null;
            }
        }

        return null;
    }

    /// <summary>The removed stretch just after <paramref name="part"/> in the recording (or clip) it is from; null when there is none.</summary>
    public TimeRange? RemovedAfter(TimeRange part)
    {
        var media = MediaOf(part.EndMs - 1);
        foreach (var removed in Removed)
        {
            if (removed.StartMs == part.EndMs)
            {
                var end = Math.Min(removed.EndMs, media.EndMs);
                return end > removed.StartMs ? new TimeRange(removed.StartMs, end) : null;
            }
        }

        return null;
    }

    /// <summary>Which of <see cref="PartOrder"/> plays at <paramref name="resultMs"/>: the first whose pieces cover it, or -1.</summary>
    public int PartIndexAtResult(long resultMs)
    {
        if (resultMs < 0 || resultMs >= ResultDurationMs)
        {
            return -1;
        }

        var parts = PartPieces();
        for (var index = 0; index < parts.Count; index++)
        {
            foreach (var piece in parts[index].Pieces)
            {
                if (resultMs >= piece.ResultStartMs && resultMs < piece.ResultEndMs)
                {
                    return index;
                }
            }
        }

        return -1;
    }

    /// <summary>
    /// The stretch of the result around <paramref name="resultMs"/> that plays the recording straight on, with no cut
    /// or moved part in it: what one caption or drawing can cover in a single range of source time. Null past the end.
    /// </summary>
    public TimeRange? ContiguousResultAround(long resultMs) =>
        StretchAround(resultMs) is var (first, last) && first >= 0
            ? new TimeRange((long)Math.Round(Pieces[first].ResultStartMs), (long)Math.Round(Pieces[last].ResultEndMs))
            : null;

    /// <summary>
    /// The moment of the recording at <paramref name="resultMs"/>, read along the stretch that plays straight on around
    /// <paramref name="anchorResultMs"/> (<see cref="ContiguousResultAround"/>) and kept within it: its start before it,
    /// its end at or past its end. So a caption's end dragged up to a cut stops at the last moment before the cut, never
    /// at the first moment after it.
    /// </summary>
    public long SourceInStretch(long anchorResultMs, double resultMs)
    {
        var (first, last) = StretchAround(anchorResultMs);
        if (first < 0)
        {
            return ToSourceMs((long)Math.Round(resultMs));
        }

        if (resultMs <= Pieces[first].ResultStartMs)
        {
            return Pieces[first].Source.StartMs;
        }

        for (var index = first; index <= last; index++)
        {
            var piece = Pieces[index];
            if (resultMs < piece.ResultEndMs)
            {
                var into = Math.Max(0, resultMs - piece.ResultStartMs) * piece.Factor;
                return Math.Min(piece.Source.EndMs, piece.Source.StartMs + (long)Math.Floor(into + 1e-9));
            }
        }

        return Pieces[last].Source.EndMs;
    }

    /// <summary>The first and last of <see cref="Pieces"/> in the stretch that plays straight on around <paramref name="resultMs"/>; (-1, -1) for none.</summary>
    private (int First, int Last) StretchAround(long resultMs)
    {
        if (Pieces.Count == 0)
        {
            return (-1, -1);
        }

        var wanted = Math.Clamp(resultMs, 0, Math.Max(0, ResultDurationMs - 1));
        var first = 0;
        for (var index = 1; index <= Pieces.Count; index++)
        {
            if (index < Pieces.Count && Pieces[index].Source.StartMs == Pieces[index - 1].Source.EndMs)
            {
                continue;
            }

            // A stretch ends here: the moment is in it unless it plays later (a transition's overlap counts as the later stretch).
            var next = index < Pieces.Count ? Pieces[index].ResultStartMs : double.MaxValue;
            if (wanted >= Pieces[first].ResultStartMs && wanted < Math.Min(Pieces[index - 1].ResultEndMs, next))
            {
                return (first, index - 1);
            }

            first = index;
        }

        return (-1, -1);
    }

    /// <summary>
    /// This edit with each voice-over from <paramref name="fromResultMs"/> on moved to where the picture it was spoken
    /// over plays now, <paramref name="before"/> being the edit before the change: a voice over a part that was moved
    /// goes with it, one after a removed stretch moves up, one over a removed stretch goes to where the result carries
    /// on. Voices before <paramref name="fromResultMs"/> stay exactly where they are.
    /// </summary>
    public EditDecisionList WithVoicesKeptInStep(EditDecisionList before, long fromResultMs)
    {
        if (Voices.Count == 0)
        {
            return this;
        }

        List<VoiceOver> voices = [];
        var changed = false;
        foreach (var voice in Voices)
        {
            var atMs = voice.AtResultMs < fromResultMs ? voice.AtResultMs : before.FollowInto(this, voice.AtResultMs);
            changed |= atMs != voice.AtResultMs;
            voices.Add(voice with { AtResultMs = atMs });
        }

        return changed
            ? new EditDecisionList(
                SourceDurationMs, [.. Kept], SplitPoints, [.. Muted], Looks, SpedUp, Sound, Volumes, PartFades, Transitions, IsReordered ? PartOrder : null, Music, Clips, voices, Silenced, Markers)
            : this;
    }

    /// <summary>
    /// Where the picture at <paramref name="resultMs"/> of this edit plays in <paramref name="after"/>: the same moment
    /// of the recording, or, when that was removed, the first moment after it in this edit's order that is still kept.
    /// </summary>
    private long FollowInto(EditDecisionList after, long resultMs)
    {
        foreach (var piece in Pieces)
        {
            if (piece.ResultEndMs <= resultMs)
            {
                continue;
            }

            var into = Math.Max(0, resultMs - piece.ResultStartMs) * piece.Factor;
            var from = Math.Min(piece.Source.EndMs - 1, piece.Source.StartMs + (long)Math.Floor(into + 1e-9));
            foreach (var kept in after.Kept)
            {
                var start = Math.Max(from, kept.StartMs);
                if (start < Math.Min(piece.Source.EndMs, kept.EndMs) && after.ToResultMs(start) is { } atMs)
                {
                    return atMs;
                }
            }
        }

        return after.ResultDurationMs;
    }

    /// <summary>The stretch of source time <paramref name="sourceMs"/>'s recording or clip takes.</summary>
    private TimeRange MediaOf(long sourceMs) => ClipAt(sourceMs)?.Range ?? new TimeRange(0, RecordingDurationMs);

    private List<(TimeRange Part, IReadOnlyList<KeptPiece> Pieces)> CutPiecesAtParts()
    {
        // Kept moments never repeat, so the pieces do not overlap in source time and can be searched by their starts.
        var bySource = Pieces.OrderBy(piece => piece.Source.StartMs).ToArray();
        List<(TimeRange Part, IReadOnlyList<KeptPiece> Pieces)> parts = [];
        foreach (var part in PartOrder)
        {
            var low = 0;
            var high = bySource.Length - 1;
            var first = 0;
            while (low <= high)
            {
                var middle = (low + high) / 2;
                if (bySource[middle].Source.StartMs <= part.StartMs)
                {
                    first = middle;
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            List<KeptPiece> pieces = [];
            for (var index = first; index < bySource.Length && bySource[index].Source.StartMs < part.EndMs; index++)
            {
                var piece = bySource[index];
                var from = Math.Max(piece.Source.StartMs, part.StartMs);
                var to = Math.Min(piece.Source.EndMs, part.EndMs);
                if (to > from)
                {
                    pieces.Add(new KeptPiece(new TimeRange(from, to), piece.Factor, piece.ToResult(from)));
                }
            }

            parts.Add((part, pieces));
        }

        return parts;
    }
}
