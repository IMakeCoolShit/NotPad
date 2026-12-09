using System.Buffers.Binary;

namespace NotPad.Core.Recording.Editing.Sequence;

/// <summary>
/// An edit laid out as a major editor's timeline: tracks of clips in result time, the cuts between the parts, the
/// frame's aims, the music's loop seams and the moments a drag snaps to. A pure view of the edit: nothing here is saved
/// or played, so the preview and the save stay exactly as they are.
/// </summary>
/// <remarks>
/// Built once per edit, never per frame. The parts on V1 touch, never overlap: a transition's overlap is split at its
/// middle, where the cut is drawn. V3, V2 and A3 grow extra rows when their clips overlap in time, packed by start (and
/// id, so the rows are stable); a look that shows over a cut or a moved part is a clip for each stretch it shows in.
/// </remarks>
internal sealed class SequenceLayout
{
    internal const string BLUR_LABEL = "Blur";
    internal const string BLACK_BOX_LABEL = "Black box";
    internal const string ARROW_LABEL = "Arrow";
    internal const string BOX_LABEL = "Box";
    internal const string ZOOM_LABEL = "Zoom";
    internal const string PANNING_ZOOM_LABEL = "Zoom · pans";

    /// <summary>The music's clip id: there is only ever one.</summary>
    public static readonly Guid MusicId = new("6d7573b1-0000-4000-8000-000000000a02");

    private const byte VIDEO_SALT = 1;
    private const byte SOUND_SALT = 2;

    private static readonly SequenceTrackKind[] _tracks = Enum.GetValues<SequenceTrackKind>();

    private readonly Dictionary<SequenceTrackKind, Track> _byTrack;
    private readonly Dictionary<Guid, SequenceItem> _byId;

    private SequenceLayout(
        long durationMs,
        Dictionary<SequenceTrackKind, Track> byTrack,
        IReadOnlyList<SequenceCut> cuts,
        IReadOnlyList<SequenceKeyframe> keyframes,
        IReadOnlyList<long> loopSeamsMs,
        IReadOnlyList<long> snapPointsMs)
    {
        DurationMs = durationMs;
        _byTrack = byTrack;
        Cuts = cuts;
        Keyframes = keyframes;
        LoopSeamsMs = loopSeamsMs;
        SnapPointsMs = snapPointsMs;
        _byId = [];
        foreach (var track in _tracks)
        {
            foreach (var item in byTrack[track].Items)
            {
                _byId.TryAdd(item.Id, item);
            }
        }
    }

    /// <summary>Nothing open: every track empty.</summary>
    public static SequenceLayout Empty { get; } = new(0, _tracks.ToDictionary(track => track, _ => Track.None), [], [], [], []);

    /// <summary>The result's length: where the timeline ends.</summary>
    public long DurationMs { get; }

    /// <summary>Where each V1 part passes into the next, in order.</summary>
    public IReadOnlyList<SequenceCut> Cuts { get; }

    /// <summary>The frame's aims that are in the result, in order.</summary>
    public IReadOnlyList<SequenceKeyframe> Keyframes { get; }

    /// <summary>Where the music starts over, in result milliseconds; empty when it does not loop.</summary>
    public IReadOnlyList<long> LoopSeamsMs { get; }

    /// <summary>The moments a drag snaps to, in result milliseconds: sorted, each once.</summary>
    public IReadOnlyList<long> SnapPointsMs { get; }

    /// <summary>The id a part's clip on V1 has: made from its source range, so the same range always has the same id.</summary>
    public static Guid PartId(TimeRange source) => IdOf(source, VIDEO_SALT);

    /// <summary>The id a part's sound has on A1.</summary>
    public static Guid SoundId(TimeRange source) => IdOf(source, SOUND_SALT);

    /// <summary>Lays <paramref name="edits"/> out as tracks and clips.</summary>
    public static SequenceLayout Build(EditDecisionList edits, SequenceLayoutOptions options)
    {
        var parts = edits.PartPieces();
        var (video, sound, cuts) = LayParts(edits, parts, options);
        List<SequenceItem> text = [];
        List<SequenceItem> effects = [];
        var looks = edits.Looks;
        foreach (var caption in looks.Captions)
        {
            AddFragments(text, edits, caption.Id, SequenceTrackKind.Text, caption.IsCard ? SequenceItemKind.Card : SequenceItemKind.Caption, caption.Shown, caption.Text);
        }

        foreach (var hidden in looks.Hidden)
        {
            AddFragments(effects, edits, hidden.Id, SequenceTrackKind.Effects, SequenceItemKind.HiddenArea, hidden.Shown, hidden.Style == HideStyle.Solid ? BLACK_BOX_LABEL : BLUR_LABEL);
        }

        foreach (var mark in looks.Marks)
        {
            var isBox = mark.Shape == MarkShape.Box;
            AddFragments(effects, edits, mark.Id, SequenceTrackKind.Effects, isBox ? SequenceItemKind.Box : SequenceItemKind.Arrow, mark.Shown, isBox ? BOX_LABEL : ARROW_LABEL);
        }

        foreach (var zoom in looks.Zooms)
        {
            AddFragments(effects, edits, zoom.Id, SequenceTrackKind.Effects, SequenceItemKind.Zoom, zoom.Shown, zoom.Moves ? PANNING_ZOOM_LABEL : ZOOM_LABEL);
        }

        List<SequenceItem> music = [];
        List<long> seams = [];
        if (edits.Music is { } song && edits.ResultDurationMs > 0)
        {
            var duration = edits.ResultDurationMs;
            var plays = song.InResult(duration);
            music.Add(new SequenceItem(
                MusicId, SequenceTrackKind.Music, SequenceItemKind.Music, plays, 0, song.Name,
                Gain: song.ClampedVolume, FadeInMs: song.FadeInLengthMs(duration), FadeOutMs: song.FadeOutLengthMs(duration)));

            // Where the song starts over: the rest of the file after its trimmed start, then every whole file.
            for (var seam = plays.StartMs + song.LengthMs - (song.FromMs % Math.Max(1, song.LengthMs)); song.LengthMs > 0 && seam < plays.EndMs; seam += song.LengthMs)
            {
                seams.Add(seam);
            }
        }

        List<SequenceItem> voices = [.. edits.Voices.Select(voice => new SequenceItem(
            voice.Id, SequenceTrackKind.Voice, SequenceItemKind.Voice, voice.InResult, 0, voice.Name, Gain: voice.ClampedVolume))];

        List<SequenceKeyframe> keyframes = [];
        foreach (var aim in looks.Aims)
        {
            if (edits.ToResultMs(aim.AtMs) is { } atMs)
            {
                keyframes.Add(new SequenceKeyframe(aim.Id, atMs, aim.X));
            }
        }

        keyframes.Sort((one, other) => one.AtResultMs.CompareTo(other.AtResultMs));
        Dictionary<SequenceTrackKind, Track> byTrack = new()
        {
            [SequenceTrackKind.Text] = Track.Packed(text),
            [SequenceTrackKind.Effects] = Track.Packed(effects),
            [SequenceTrackKind.Video] = Track.OneRow(video),
            [SequenceTrackKind.RecordingSound] = Track.OneRow(sound),
            [SequenceTrackKind.Music] = Track.OneRow(music),
            [SequenceTrackKind.Voice] = Track.Packed(voices),
        };

        return new SequenceLayout(edits.ResultDurationMs, byTrack, cuts, keyframes, seams, SnapPoints(edits, byTrack, cuts, keyframes, options));
    }

    /// <summary>The clips on <paramref name="track"/>, by row and then by start.</summary>
    public IReadOnlyList<SequenceItem> ItemsOn(SequenceTrackKind track) => _byTrack[track].Items;

    /// <summary>How many rows <paramref name="track"/> has: at least one, even empty.</summary>
    public int RowsOn(SequenceTrackKind track) => _byTrack[track].Rows.Count;

    /// <summary>The clip on <paramref name="track"/>'s <paramref name="row"/> at <paramref name="resultMs"/>, or null.</summary>
    public SequenceItem? ItemAt(SequenceTrackKind track, int row, long resultMs)
    {
        var rows = _byTrack[track].Rows;
        if (row < 0 || row >= rows.Count)
        {
            return null;
        }

        var items = rows[row];
        var low = 0;
        var high = items.Count - 1;
        SequenceItem? found = null;
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (items[middle].Result.StartMs <= resultMs)
            {
                found = items[middle];
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        return found is { } item && resultMs < item.Result.EndMs ? item : null;
    }

    /// <summary>The clip with <paramref name="id"/>, the first stretch of a look in pieces; null when there is none.</summary>
    public SequenceItem? Find(Guid id) => _byId.GetValueOrDefault(id);

    /// <summary>The cut whose part after it starts at <paramref name="joinSourceMs"/>, or null.</summary>
    public SequenceCut? CutAt(long joinSourceMs) => Cuts.FirstOrDefault(cut => cut.JoinSourceMs == joinSourceMs);

    /// <summary>The cut nearest <paramref name="resultMs"/>, or null when there is none.</summary>
    public SequenceCut? NearestCut(double resultMs) => Cuts.Count == 0 ? null : Cuts.MinBy(cut => Math.Abs(cut.AtResultMs - resultMs));

    private static Guid IdOf(TimeRange source, byte salt)
    {
        // The two ends say which part it is; a source is far shorter than 2^56 ms, so the top byte is free for the track.
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, source.StartMs);
        BinaryPrimitives.WriteInt64LittleEndian(bytes[8..], source.EndMs);
        bytes[7] ^= salt;
        return new Guid(bytes);
    }

    /// <summary>V1's parts and A1's sounds, touching, with the cuts between them.</summary>
    private static (List<SequenceItem> Video, List<SequenceItem> Sound, List<SequenceCut> Cuts) LayParts(
        EditDecisionList edits, IReadOnlyList<(TimeRange Part, IReadOnlyList<KeptPiece> Pieces)> parts, SequenceLayoutOptions options)
    {
        List<SequenceItem> video = [];
        List<SequenceItem> sound = [];
        List<SequenceCut> cuts = [];
        if (parts.Count == 0)
        {
            return (video, sound, cuts);
        }

        var removed = edits.Removed;
        Dictionary<long, TimeRange> removedEndingAt = [];
        Dictionary<long, TimeRange> removedStartingAt = [];
        foreach (var range in removed)
        {
            removedEndingAt[range.EndMs] = range;
            removedStartingAt[range.StartMs] = range;
        }

        HashSet<TimeRange> moved = [.. edits.MovedParts];
        HashSet<long> joins = [.. edits.JoinPoints];
        HashSet<long> splits = [.. edits.SplitPoints];
        Dictionary<(long, FadeEdge), long> fades = edits.PartFades.ToDictionary(fade => (fade.EdgeMs, fade.Edge), fade => fade.LengthMs);
        var seqParts = new SequencePart[parts.Count];
        for (var index = 0; index < parts.Count; index++)
        {
            var (part, pieces) = parts[index];
            var clip = edits.ClipAt(part.StartMs);
            var media = clip?.Range ?? new TimeRange(0, edits.RecordingDurationMs);
            seqParts[index] = new SequencePart(
                part,
                pieces,
                clip?.Id,
                clip?.Name ?? options.RecordingName,
                clip?.Kind,
                index,
                moved.Contains(part),
                removedEndingAt.TryGetValue(part.StartMs, out var before) ? Within(before, media) : null,
                removedStartingAt.TryGetValue(part.EndMs, out var after) ? Within(after, media) : null);
        }

        for (var index = 1; index < seqParts.Length; index++)
        {
            var (before, after) = (seqParts[index - 1], seqParts[index]);
            var atMs = (long)Math.Round((before.ResultEndMs + after.ResultStartMs) / 2);
            cuts.Add(new SequenceCut(
                atMs,
                after.Source.StartMs,
                joins.Contains(after.Source.StartMs),
                before.Source.EndMs == after.Source.StartMs && splits.Contains(after.Source.StartMs),
                edits.TransitionAt(after.Source.StartMs),
                before.Source,
                after.Source));
        }

        var looks = edits.Looks;
        var videoFadeMs = PictureLooks.FadeLengthMs(edits.ResultDurationMs, looks.FadeMs);
        for (var index = 0; index < seqParts.Length; index++)
        {
            var part = seqParts[index];
            var start = index == 0 ? (long)Math.Round(part.ResultStartMs) : cuts[index - 1].AtResultMs;
            var end = index == seqParts.Length - 1 ? (long)Math.Round(part.ResultEndMs) : cuts[index].AtResultMs;
            var result = new TimeRange(start, Math.Max(start, end));
            video.Add(new SequenceItem(
                PartId(part.Source), SequenceTrackKind.Video, SequenceItemKind.Part, result, 0, part.Name, part,
                FadeInMs: index == 0 && looks.FadeIn ? videoFadeMs : 0,
                FadeOutMs: index == seqParts.Length - 1 && looks.FadeOut ? videoFadeMs : 0));
            sound.Add(new SequenceItem(
                SoundId(part.Source), SequenceTrackKind.RecordingSound, SequenceItemKind.Sound, result, 0, part.Name, part,
                SoundOf(edits, part, options.QuietRanges),
                edits.VolumeAt(part.Source.StartMs),
                fades.GetValueOrDefault((part.Source.StartMs, FadeEdge.In)),
                fades.GetValueOrDefault((part.Source.EndMs, FadeEdge.Out))));
        }

        return (video, sound, cuts);
    }

    private static TimeRange? Within(TimeRange range, TimeRange media)
    {
        var clipped = new TimeRange(Math.Max(range.StartMs, media.StartMs), Math.Min(range.EndMs, media.EndMs));
        return clipped.LengthMs > 0 ? clipped : null;
    }

    /// <summary>The part's muted, louder or quieter, and quiet stretches, moved to result time through its own pieces.</summary>
    private static SequenceSound SoundOf(EditDecisionList edits, SequencePart part, IReadOnlyList<TimeRange> quiet)
    {
        var muted = Through(part, edits.Muted);
        var quietShown = Through(part, quiet);
        List<SequenceVolume> volumes = [];
        foreach (var volume in edits.Volumes)
        {
            foreach (var result in Through(part, [volume.Range]))
            {
                volumes.Add(new SequenceVolume(result, volume.Gain));
            }
        }

        return muted.Count == 0 && volumes.Count == 0 && quietShown.Count == 0 ? SequenceSound.None : new SequenceSound(muted, volumes, quietShown);
    }

    /// <summary>Where the share of <paramref name="ranges"/> inside <paramref name="part"/> plays, in result time.</summary>
    private static List<TimeRange> Through(SequencePart part, IReadOnlyList<TimeRange> ranges)
    {
        List<TimeRange> result = [];
        foreach (var range in ranges)
        {
            if (range.EndMs <= part.Source.StartMs || range.StartMs >= part.Source.EndMs)
            {
                continue;
            }

            foreach (var piece in part.Pieces)
            {
                var from = Math.Max(piece.Source.StartMs, range.StartMs);
                var to = Math.Min(piece.Source.EndMs, range.EndMs);
                if (to > from)
                {
                    var mapped = new TimeRange((long)Math.Round(piece.ToResult(from)), (long)Math.Round(piece.ToResult(to)));
                    if (result.Count > 0 && result[^1].EndMs == mapped.StartMs)
                    {
                        result[^1] = new TimeRange(result[^1].StartMs, mapped.EndMs);
                    }
                    else if (mapped.LengthMs > 0)
                    {
                        result.Add(mapped);
                    }
                }
            }
        }

        return result;
    }

    /// <summary>A look's clips: one for each stretch of the result it shows in.</summary>
    private static void AddFragments(
        List<SequenceItem> items, EditDecisionList edits, Guid id, SequenceTrackKind track, SequenceItemKind kind, TimeRange shown, string label)
    {
        var fragment = 0;
        foreach (var result in StretchesOf(edits, shown))
        {
            items.Add(new SequenceItem(id, track, kind, result, 0, label, Fragment: fragment++));
        }
    }

    /// <summary>
    /// Where <paramref name="shown"/> plays, one stretch for each run of the recording that plays straight on: a cut or a
    /// move inside it starts a new stretch even where the two touch in the result, so each can be dragged on its own.
    /// </summary>
    private static List<TimeRange> StretchesOf(EditDecisionList edits, TimeRange shown)
    {
        List<TimeRange> stretches = [];
        long? followsAt = null;
        foreach (var piece in edits.Pieces)
        {
            var from = Math.Max(piece.Source.StartMs, shown.StartMs);
            var to = Math.Min(piece.Source.EndMs, shown.EndMs);
            if (to <= from)
            {
                followsAt = null;
                continue;
            }

            var start = (long)Math.Round(piece.ResultStartMs + ((from - piece.Source.StartMs) / piece.Factor));
            var end = (long)Math.Round(piece.ResultStartMs + ((to - piece.Source.StartMs) / piece.Factor));
            if (end <= start)
            {
                continue;
            }

            if (followsAt == from && stretches.Count > 0)
            {
                stretches[^1] = new TimeRange(stretches[^1].StartMs, Math.Max(stretches[^1].EndMs, end));
            }
            else
            {
                stretches.Add(new TimeRange(start, end));
            }

            followsAt = to == piece.Source.EndMs ? to : null;
        }

        stretches.Sort((one, other) => one.StartMs.CompareTo(other.StartMs));
        return stretches;
    }

    private static List<long> SnapPoints(
        EditDecisionList edits, Dictionary<SequenceTrackKind, Track> byTrack, IReadOnlyList<SequenceCut> cuts, IReadOnlyList<SequenceKeyframe> keyframes, SequenceLayoutOptions options)
    {
        HashSet<long> points = [0, edits.ResultDurationMs];
        foreach (var track in byTrack.Values)
        {
            foreach (var item in track.Items)
            {
                points.Add(item.Result.StartMs);
                points.Add(item.Result.EndMs);
            }
        }

        foreach (var cut in cuts)
        {
            points.Add(cut.AtResultMs);
        }

        foreach (var keyframe in keyframes)
        {
            points.Add(keyframe.AtResultMs);
        }

        foreach (var sourceMs in options.SnapSourceMs ?? [])
        {
            if (edits.ToResultMs(sourceMs) is { } resultMs)
            {
                points.Add(resultMs);
            }
        }

        return [.. points.Order()];
    }

    /// <summary>One track's clips, all together by row and start, and row by row by start.</summary>
    private sealed class Track(IReadOnlyList<SequenceItem> items, IReadOnlyList<IReadOnlyList<SequenceItem>> rows)
    {
        public static Track None { get; } = new([], [[]]);

        public IReadOnlyList<SequenceItem> Items => items;

        public IReadOnlyList<IReadOnlyList<SequenceItem>> Rows => rows;

        /// <summary>Clips that never overlap (V1, A1, A2), in one row by start.</summary>
        public static Track OneRow(List<SequenceItem> items)
        {
            items.Sort((one, other) => one.Result.StartMs.CompareTo(other.Result.StartMs));
            return new Track(items, [items]);
        }

        /// <summary>Clips that may overlap, each in the first row free at its start, taken by start and then id.</summary>
        public static Track Packed(List<SequenceItem> items)
        {
            List<List<SequenceItem>> rows = [];
            List<long> rowEnds = [];
            foreach (var item in items.OrderBy(item => item.Result.StartMs).ThenBy(item => item.Id).ThenBy(item => item.Fragment))
            {
                var row = rowEnds.FindIndex(end => end <= item.Result.StartMs);
                if (row < 0)
                {
                    row = rows.Count;
                    rows.Add([]);
                    rowEnds.Add(0);
                }

                rows[row].Add(item with { Row = row });
                rowEnds[row] = item.Result.EndMs;
            }

            if (rows.Count == 0)
            {
                rows.Add([]);
            }

            return new Track([.. rows.SelectMany(row => row)], rows);
        }
    }
}
