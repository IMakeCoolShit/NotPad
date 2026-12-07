using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using NotPad.Converters;
using NotPad.Core.Recording.Editing;

namespace NotPad.ViewModels;

/// <summary>
/// Editing by parts: splitting at the playhead, selecting a part by clicking it, and the list of what has been removed,
/// each entry a jump to it or a way to bring it back. Every change is one undo step, like trim and cut.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    private const string SPLIT_TIP = "Split the part under the playhead in two, so either side can be selected and removed (S)";
    private const string ONE_CUT_TEXT = "1 cut";
    private const string CUTS_FORMAT = "{0} cuts";
    private const string ONE_TRIM_TEXT = "1 trim";
    private const string TRIMS_FORMAT = "{0} trims";
    private const string COUNTS_FORMAT = "{0}, {1}";
    private const string REMOVED_FORMAT = "{0} · {1} removed";
    private const string SECONDS_FORMAT = "{0:0.0} s";
    private const string RANGE_SEPARATOR = " – ";
    private const string FROM_START_TEXT = "Trimmed from the start";
    private const string FROM_END_TEXT = "Trimmed from the end";
    private const string CUT_NUMBER_FORMAT = "Cut {0}";
    private const long MINUTE_MS = 60_000;

    /// <summary>The kept parts divided at the split points: what a click selects.</summary>
    public IReadOnlyList<TimeRange> Segments => Edits?.Segments ?? [];

    /// <summary>
    /// What has been removed, in time order, for the cuts list: the trims at either end by name, the cuts between
    /// numbered "Cut 1", "Cut 2"…, as the timeline labels them.
    /// </summary>
    public IReadOnlyList<EditorCut> Cuts => Edits is { } edits ? ToCuts(edits.Removed, edits.SourceDurationMs) : [];

    public bool HasCuts => Edits is { IsUnchanged: false };

    /// <summary>"2 cuts, 1 trim · 7.0 s removed": the cuts list's button; empty with nothing removed.</summary>
    public string CutsSummaryText => Edits is { IsUnchanged: false } edits
        ? string.Format(CultureInfo.CurrentCulture, REMOVED_FORMAT, CountText(edits), FormatLength(edits.SourceDurationMs - edits.ResultDurationMs))
        : string.Empty;

    /// <summary>"2 cuts": the button's words on a narrow window.</summary>
    public string CutsCountText => Edits is { IsUnchanged: false } edits ? CountText(edits) : string.Empty;

    public string SplitToolTip => SPLIT_TIP;

    /// <summary>S: divides the part under the playhead there, so each side can be clicked and removed on its own.</summary>
    [RelayCommand(CanExecute = nameof(HasRecording))]
    private void SplitAtPlayhead() => Apply(edits => edits.Split((long)PositionMs));

    /// <summary>
    /// A click on the timeline (not a drag): selects the part under it once the recording has been divided, so Delete
    /// removes it and T keeps only it; a click on a removed part drops the selection. While only In is marked the click
    /// just moves the playhead, so the end can still be marked with O.
    /// </summary>
    public void SelectPartAt(long sourceMs)
    {
        if (Edits is not { } edits || IsSaving || (InMs.HasValue && !OutMs.HasValue) || edits.Segments.Count <= 1)
        {
            return;
        }

        var segment = edits.Segments.FirstOrDefault(range => range.Contains(sourceMs));
        if (segment.LengthMs > 0)
        {
            InMs = segment.StartMs;
            OutMs = segment.EndMs;
        }
        else if (HasSelection)
        {
            ClearMarks();
        }
    }

    /// <summary>Moves the playhead to the start of a removed part, and the lanes to show it.</summary>
    [RelayCommand]
    private void JumpToCut(EditorCut? cut)
    {
        if (cut != null)
        {
            JumpTo(cut.StartMs);
        }
    }

    /// <summary>Brings a removed part back, as one undo step, leaving the other cuts as they are.</summary>
    [RelayCommand]
    private void RestoreCut(EditorCut? cut)
    {
        if (cut != null)
        {
            Apply(edits => edits.Restore(cut.StartMs, cut.EndMs));
        }
    }

    /// <summary>"2 cuts", "1 trim" or "2 cuts, 1 trim": the cuts between kept parts and the ends trimmed, as the list names them.</summary>
    private static string CountText(EditDecisionList edits)
    {
        var removed = edits.Removed;
        var trims = removed.Count(range => range.StartMs == 0 || range.EndMs >= edits.SourceDurationMs);
        var cuts = removed.Count - trims;
        var cutsText = cuts == 1 ? ONE_CUT_TEXT : string.Format(CultureInfo.CurrentCulture, CUTS_FORMAT, cuts);
        var trimsText = trims == 1 ? ONE_TRIM_TEXT : string.Format(CultureInfo.CurrentCulture, TRIMS_FORMAT, trims);
        return cuts == 0 ? trimsText
            : trims == 0 ? cutsText
            : string.Format(CultureInfo.CurrentCulture, COUNTS_FORMAT, cutsText, trimsText);
    }

    /// <summary>A length in words: seconds to a tenth under a minute, minutes and seconds beyond.</summary>
    internal static string FormatLength(long ms) =>
        ms < MINUTE_MS ? string.Format(CultureInfo.CurrentCulture, SECONDS_FORMAT, ms / 1000d) : DurationConverter.FormatTenths(ms);

    /// <summary>
    /// What a removed part is called: "Trimmed from the start" or "from the end" at either edge, else "Cut" and its
    /// number among the cuts between, counted in time order, as the timeline labels them.
    /// </summary>
    private static string CutName(TimeRange range, long sourceDurationMs, int cutNumber) =>
        range.StartMs == 0 ? FROM_START_TEXT
        : range.EndMs >= sourceDurationMs ? FROM_END_TEXT
        : string.Format(CultureInfo.CurrentCulture, CUT_NUMBER_FORMAT, cutNumber);

    private static List<EditorCut> ToCuts(IReadOnlyList<TimeRange> removed, long sourceDurationMs)
    {
        List<EditorCut> cuts = [];
        var number = 0;
        foreach (var range in removed)
        {
            var isMiddle = range.StartMs > 0 && range.EndMs < sourceDurationMs;
            if (isMiddle)
            {
                number++;
            }

            cuts.Add(new EditorCut(
                range.StartMs,
                range.EndMs,
                CutName(range, sourceDurationMs, number),
                DurationConverter.FormatTenths(range.StartMs) + RANGE_SEPARATOR + DurationConverter.FormatTenths(range.EndMs),
                FormatLength(range.LengthMs)));
        }

        return cuts;
    }
}

/// <summary>One removed part in the editor's cuts list: where it is, what kind it is, and how long.</summary>
internal sealed record EditorCut(long StartMs, long EndMs, string KindText, string RangeText, string LengthText);
