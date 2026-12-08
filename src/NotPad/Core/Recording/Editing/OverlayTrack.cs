using System.Globalization;
using System.Text;

namespace NotPad.Core.Recording.Editing;

/// <summary>One caption or mark to lay over the picture: its place in its list, when it shows (result time), and whether it stays still.</summary>
internal readonly record struct OverlayItem(int Index, IReadOnlyList<TimeRange> Shown, bool Still);

/// <summary>A stretch of the result over which the same items show, in the order they are drawn: none, one or several.</summary>
internal readonly record struct OverlayState(TimeRange Span, IReadOnlyList<int> Items);

/// <summary>
/// One picture input laid over the video: a single item, or (<see cref="States"/> set) a track of several still items
/// played one after another as a list of pictures, each showing for its stretch.
/// </summary>
internal sealed record OverlayLayer(IReadOnlyList<int> Items, IReadOnlyList<TimeRange> Shown, IReadOnlyList<OverlayState>? States)
{
    public bool IsTrack => States != null;
}

/// <summary>
/// Hidden areas blurred alike (or, <see cref="Blur"/> null, all those covered), laid over as one group from a track of
/// pictures of their boxes.
/// </summary>
internal sealed record HiddenGroup((int Luma, int Chroma)? Blur, IReadOnlyList<OverlayItem> Areas)
{
    public IReadOnlyList<OverlayState> States { get; } = OverlayTrack.States(Areas);

    public IReadOnlyList<TimeRange> Shown { get; } = OverlayTrack.Union(Areas.SelectMany(area => area.Shown));
}

/// <summary>What a save lays over the picture from inputs of its own: captions, then marks, then hidden areas in groups (null when few).</summary>
internal sealed record OverlayPlan(IReadOnlyList<OverlayLayer> Captions, IReadOnlyList<OverlayLayer> Marks, IReadOnlyList<HiddenGroup>? Hidden);

/// <summary>
/// Groups the captions or marks of a save into as few picture inputs as their order allows. Every input costs ffmpeg a
/// reader, a decoder and an overlay holding a whole frame, so three hundred captions as three hundred inputs need
/// gigabytes and a command line longer than Windows starts. Still items next to each other in drawing order become one
/// track instead: an ffconcat list of pictures timed to the millisecond, a picture of several items where they overlap,
/// a clear one between them. An animated item stays an input of its own, where it is in the order, so what is drawn
/// over what is as the preview draws it.
/// </summary>
internal static class OverlayTrack
{
    /// <summary>Each picture in a list is read at a millisecond's precision, not ffmpeg's 25 a second for a still.</summary>
    private const string PICTURE_RATE = "1000";
    private const string LIST_HEADER = "ffconcat version 1.0";

    /// <summary>The items in drawing order (those that never show left out), made into inputs.</summary>
    public static IReadOnlyList<OverlayLayer> Plan(IReadOnlyList<OverlayItem> items)
    {
        List<OverlayLayer> layers = [];
        List<OverlayItem> run = [];
        foreach (var item in items.Where(item => item.Shown.Count > 0))
        {
            if (item.Still)
            {
                run.Add(item);
                continue;
            }

            Flush(layers, run);
            layers.Add(new OverlayLayer([item.Index], item.Shown, null));
        }

        Flush(layers, run);
        return layers;
    }

    /// <summary>
    /// The ffconcat list for a track: each stretch's picture for its length, from the start of the result, then a clear
    /// picture for the rest. <paramref name="pictureOf"/> names the picture for a stretch's items.
    /// </summary>
    public static string ConcatList(IReadOnlyList<OverlayState> states, Func<int, OverlayState, string> pictureOf, string clearPicture)
    {
        StringBuilder list = new();
        list.Append(LIST_HEADER).Append('\n');
        for (var index = 0; index < states.Count; index++)
        {
            AppendEntry(list, pictureOf(index, states[index]));
            list.Append(CultureInfo.InvariantCulture, $"duration {FfmpegProcess.Seconds(states[index].Span.LengthMs)}\n");
        }

        AppendEntry(list, clearPicture);
        return list.ToString();
    }

    /// <summary>
    /// The stretches of the result over which the same items show, from 0 to the last item's end, the items in drawing
    /// order; a stretch where none show has none.
    /// </summary>
    public static IReadOnlyList<OverlayState> States(IReadOnlyList<OverlayItem> run)
    {
        var edges = run.SelectMany(item => item.Shown).SelectMany(range => new[] { range.StartMs, range.EndMs }).Append(0).Distinct().Order().ToList();
        List<OverlayState> states = [];
        for (var index = 0; index < edges.Count - 1; index++)
        {
            var span = new TimeRange(edges[index], edges[index + 1]);
            List<int> showing = [.. run.Where(item => item.Shown.Any(range => range.Contains(span.StartMs))).Select(item => item.Index)];
            if (states.Count > 0 && states[^1].Items.SequenceEqual(showing))
            {
                states[^1] = states[^1] with { Span = new TimeRange(states[^1].Span.StartMs, span.EndMs) };
            }
            else
            {
                states.Add(new OverlayState(span, showing));
            }
        }

        return states;
    }

    /// <summary>Ranges joined where they touch or overlap, in order.</summary>
    public static IReadOnlyList<TimeRange> Union(IEnumerable<TimeRange> ranges)
    {
        List<TimeRange> joined = [];
        foreach (var range in ranges.Where(range => range.LengthMs > 0).OrderBy(range => range.StartMs))
        {
            if (joined.Count > 0 && range.StartMs <= joined[^1].EndMs)
            {
                joined[^1] = new TimeRange(joined[^1].StartMs, Math.Max(joined[^1].EndMs, range.EndMs));
            }
            else
            {
                joined.Add(range);
            }
        }

        return joined;
    }

    private static void AppendEntry(StringBuilder list, string picture) =>
        list.Append("file '").Append(picture.Replace("'", @"'\''", StringComparison.Ordinal)).Append("'\n")
            .Append("option framerate ").Append(PICTURE_RATE).Append('\n');

    /// <summary>Still items in a row: one input as it always was when alone, else a track.</summary>
    private static void Flush(List<OverlayLayer> layers, List<OverlayItem> run)
    {
        if (run.Count == 1)
        {
            layers.Add(new OverlayLayer([run[0].Index], run[0].Shown, null));
        }
        else if (run.Count > 0)
        {
            layers.Add(new OverlayLayer([.. run.Select(item => item.Index)], Union(run.SelectMany(item => item.Shown)), States(run)));
        }

        run.Clear();
    }
}
