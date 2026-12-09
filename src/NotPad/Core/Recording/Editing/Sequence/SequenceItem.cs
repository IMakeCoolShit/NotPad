namespace NotPad.Core.Recording.Editing.Sequence;

/// <summary>
/// One clip on the timeline, in result time: a part on V1, its sound on A1, a caption, drawing or close-up on V3 or V2,
/// the music on A2 or a voice-over on A3.
/// </summary>
/// <param name="Id">
/// Which one it is: the look's, voice's or music's own id, or for a part an id made from its source range
/// (<see cref="SequenceLayout.PartId"/>), so it is the same after an unrelated edit and gone once the part changes.
/// </param>
/// <param name="Result">Where it shows, in result milliseconds.</param>
/// <param name="Row">Which row of its track it sits in (0 the first), so clips at the same time never overlap.</param>
/// <param name="Label">The words on it.</param>
/// <param name="Part">The part it is, on V1 and A1.</param>
/// <param name="Sound">What is done to the part's sound, on A1.</param>
/// <param name="Gain">How loud: the part's volume where it starts, the music's or the voice's; 1 as recorded.</param>
/// <param name="FadeInMs">How long it fades in at its start: the video's fade on the first part, a sound fade, the music's.</param>
/// <param name="FadeOutMs">How long it fades out at its end.</param>
/// <param name="Fragment">
/// Which piece of the item it is, with the same <paramref name="Id"/>: 0, as every clip is one piece now that a look is
/// a timeline item of its own; kept so clips are matched by it alike.
/// </param>
internal sealed record SequenceItem(
    Guid Id,
    SequenceTrackKind Track,
    SequenceItemKind Kind,
    TimeRange Result,
    int Row,
    string Label,
    SequencePart? Part = null,
    SequenceSound? Sound = null,
    double Gain = 1,
    long FadeInMs = 0,
    long FadeOutMs = 0,
    int Fragment = 0);

/// <summary>A part of the recording or an added clip as V1 and A1 show it.</summary>
/// <param name="Source">The part, in source time.</param>
/// <param name="Pieces">What plays it, with each piece's speed and place in the result.</param>
/// <param name="ClipId">The added clip it is from, or null for the recording itself.</param>
/// <param name="Name">The recording's or the clip's name.</param>
/// <param name="Kind">What the added clip was made from, or null for the recording itself.</param>
/// <param name="Place">Where it plays among the parts: 0 first.</param>
/// <param name="IsMoved">True when it plays somewhere other than where it was recorded.</param>
/// <param name="RemovedBefore">The removed stretch touching its start, which dragging its start outward brings back.</param>
/// <param name="RemovedAfter">The removed stretch touching its end.</param>
internal sealed record SequencePart(
    TimeRange Source,
    IReadOnlyList<KeptPiece> Pieces,
    Guid? ClipId,
    string Name,
    ClipKind? Kind,
    int Place,
    bool IsMoved,
    TimeRange? RemovedBefore,
    TimeRange? RemovedAfter)
{
    /// <summary>Where it starts playing in the result, unrounded.</summary>
    public double ResultStartMs => Pieces.Count == 0 ? 0 : Pieces.Min(piece => piece.ResultStartMs);

    /// <summary>Where it stops playing in the result, unrounded; a transition after it overlaps the next part.</summary>
    public double ResultEndMs => Pieces.Count == 0 ? 0 : Pieces.Max(piece => piece.ResultEndMs);

    /// <summary>True when it plays faster or slower than recorded somewhere.</summary>
    public bool IsSpedUp => Pieces.Any(piece => piece.Factor != 1);

    /// <summary>
    /// The moment of the part at <paramref name="resultMs"/> of the result, through its own pieces (so a transition's
    /// overlap counts as this part's), kept within the part: before it, its start; past it, its end.
    /// </summary>
    public long ToSourceMs(double resultMs)
    {
        if (Pieces.Count == 0 || resultMs <= Pieces[0].ResultStartMs)
        {
            return Source.StartMs;
        }

        foreach (var piece in Pieces)
        {
            if (resultMs < piece.ResultEndMs)
            {
                var into = Math.Max(0, resultMs - piece.ResultStartMs) * piece.Factor;
                return Math.Min(piece.Source.EndMs, piece.Source.StartMs + (long)Math.Floor(into + 1e-9));
            }
        }

        return Source.EndMs;
    }

    /// <summary>Where <paramref name="sourceMs"/> of the part plays in the result, unrounded; kept within the part.</summary>
    public double ToResultMs(long sourceMs)
    {
        foreach (var piece in Pieces)
        {
            if (sourceMs < piece.Source.EndMs)
            {
                return piece.ToResult(Math.Max(sourceMs, piece.Source.StartMs));
            }
        }

        return ResultEndMs;
    }
}

/// <summary>Where one V1 part passes into the next.</summary>
/// <param name="AtResultMs">Where in the result: the middle of a transition's overlap, else where the one ends and the next starts.</param>
/// <param name="JoinSourceMs">The start of the part after it, in source time: where a transition into it is kept.</param>
/// <param name="IsJoin">True when it can take a transition: every cut between parts can.</param>
/// <param name="IsSplitOnly">True when the two parts follow on in the recording, so they can be joined back into one.</param>
/// <param name="Transition">How the result passes through it, or null for a plain cut.</param>
/// <param name="Before">The part before it, in source time.</param>
/// <param name="After">The part after it, in source time.</param>
internal sealed record SequenceCut(
    long AtResultMs, long JoinSourceMs, bool IsJoin, bool IsSplitOnly, JoinTransition? Transition, TimeRange Before, TimeRange After);

/// <summary>A phone's or square's frame aimed at a moment, as a diamond on V1.</summary>
/// <param name="AimId">The aim's id.</param>
/// <param name="AtResultMs">Where in the result it takes hold.</param>
/// <param name="X">Where the frame's middle is across the picture, as a share of its width.</param>
internal sealed record SequenceKeyframe(Guid AimId, long AtResultMs, double X);

/// <summary>What is done to one part's sound, in result time, for A1 to draw.</summary>
/// <param name="Muted">The stretches silenced.</param>
/// <param name="Volumes">The stretches louder or quieter than recorded.</param>
/// <param name="Quiet">The quiet stretches found, while they are shown.</param>
internal sealed record SequenceSound(IReadOnlyList<TimeRange> Muted, IReadOnlyList<SequenceVolume> Volumes, IReadOnlyList<TimeRange> Quiet)
{
    /// <summary>Nothing done to the sound.</summary>
    public static SequenceSound None { get; } = new([], [], []);
}

/// <summary>A stretch of a part's sound played at <paramref name="Gain"/> (1 as recorded), in result time.</summary>
internal readonly record struct SequenceVolume(TimeRange Result, double Gain);
