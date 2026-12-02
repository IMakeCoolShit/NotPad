using NotPad.Core;
using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>Carrying line functions from an old text to a new one by line text.</summary>
public sealed class LineFunctionRemapTests
{
    private const LineFunction NONE = LineFunction.None;
    private const LineFunction TODO = LineFunction.ToDo;
    private const LineFunction DONE = LineFunction.Done;

    [Fact]
    public void Map_Unchanged_KeepsAll() =>
        Assert.Equal([TODO, NONE, DONE], LineFunctionRemap.Map(["a", "b", "c"], [TODO, NONE, DONE], ["a", "b", "c"]));

    [Fact]
    public void Map_LineInsertedAbove_FunctionShifts() =>
        Assert.Equal([NONE, TODO, NONE], LineFunctionRemap.Map(["a", "b"], [TODO, NONE], ["new", "a", "b"]));

    [Fact]
    public void Map_LineRemoved_LosesFunction() =>
        Assert.Equal([DONE], LineFunctionRemap.Map(["a", "b"], [TODO, DONE], ["b"]));

    [Fact]
    public void Map_LineEdited_LosesFunction() =>
        Assert.Equal([NONE, DONE], LineFunctionRemap.Map(["a", "b"], [TODO, DONE], ["a edited", "b"]));

    [Fact]
    public void Map_LineMoved_FollowsItsText() =>
        Assert.Equal([NONE, NONE, TODO], LineFunctionRemap.Map(["task", "b", "c"], [TODO, NONE, NONE], ["b", "c", "task"]));

    [Fact]
    public void Map_DuplicateTexts_KeepTheirOrder() =>
        Assert.Equal([NONE, TODO, DONE], LineFunctionRemap.Map(["a", "a"], [TODO, DONE], ["x", "a", "a"]));

    [Fact]
    public void Map_TooLargeToDiff_FallsBackToTextMatch()
    {
        var changed = LineDiff.MAX_EDIT_DISTANCE + 100;
        List<string> oldLines = [];
        List<string> newLines = [];
        for (var i = 0; i < changed; i++)
        {
            oldLines.Add("old " + i);
            newLines.Add("new " + i);
        }

        // In the middle of both sides, so the common head and tail do not reach it.
        oldLines.Insert(changed / 2, "the task");
        newLines.Insert(10, "the task");
        var oldFunctions = new LineFunction[oldLines.Count];
        oldFunctions[changed / 2] = TODO;
        Assert.True(LineDiff.Compute(oldLines, newLines).TooLarge);

        var mapped = LineFunctionRemap.Map(oldLines, oldFunctions, newLines);

        Assert.Equal(TODO, mapped[10]);
        Assert.Equal(1, mapped.Count(function => function != NONE));
    }

    [Fact]
    public void Map_NoFunctions_ReturnsAllNone() =>
        Assert.Equal([NONE, NONE, NONE], LineFunctionRemap.Map(["a"], [NONE], ["x", "y", "z"]));

    [Fact]
    public void Map_BlankFunctionLine_KeptOnlyAsSameLine()
    {
        Assert.Equal([TODO, NONE], LineFunctionRemap.Map(["", "a"], [TODO, NONE], ["", "a"]));

        // The blank line was removed and another blank line added elsewhere: the function does not jump to it.
        Assert.Equal([NONE, NONE, NONE], LineFunctionRemap.Map(["", "a", "b"], [TODO, NONE, NONE], ["a", "b", ""]));
    }

    [Fact]
    public void Map_LargeNoteWithASmallChange_StillDiffs()
    {
        // Past the diff's line cap as a whole, but the change is small: the unchanged head and tail are matched first,
        // so the duplicated function line keeps its own copy instead of the nearest one by text.
        var count = AppConstants.MAX_DIFF_LINES + 10;
        List<string> oldLines = [];
        for (var i = 0; i < count; i++)
        {
            oldLines.Add(i % 2 == 0 ? "same" : "line " + i);
        }

        List<string> newLines = [.. oldLines];
        newLines.Insert(count / 2, "inserted");
        var oldFunctions = new LineFunction[count];
        oldFunctions[count - 2] = TODO;

        var mapped = LineFunctionRemap.Map(oldLines, oldFunctions, newLines);

        Assert.Equal(TODO, mapped[count - 1]);
        Assert.Equal(1, mapped.Count(function => function != NONE));
    }

    [Fact]
    public void Map_ManyIdenticalFunctionLines_IsFastAndKeepsEveryFunction()
    {
        // 30,000 identical function lines past the diff's bounds: the text match must not be quadratic.
        const int count = 30_000;
        var oldLines = Enumerable.Repeat("call", count).Concat(Enumerable.Range(0, LineDiff.MAX_EDIT_DISTANCE + 10).Select(i => "old " + i)).ToList();
        var newLines = Enumerable.Range(0, LineDiff.MAX_EDIT_DISTANCE + 10).Select(i => "new " + i).Concat(Enumerable.Repeat("call", count)).ToList();
        var oldFunctions = Enumerable.Repeat(TODO, count).Concat(Enumerable.Repeat(NONE, LineDiff.MAX_EDIT_DISTANCE + 10)).ToArray();
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var mapped = LineFunctionRemap.Map(oldLines, oldFunctions, newLines);

        Assert.InRange(watch.ElapsedMilliseconds, 0, 5_000);
        Assert.Equal(count, mapped.Count(function => function == TODO));
    }

    [Fact]
    public void MapLines_MovedAndUnchangedLines()
    {
        var map = LineFunctionRemap.MapLines(["a", "task", "b"], ["b", "a", "x", "task"], [false, true, false]);

        // "a" is unchanged by the diff; "task" is matched by text; "b" was not asked to move and was removed and re-added.
        Assert.Equal(1, map[0]);
        Assert.Equal(3, map[1]);
    }

    [Fact]
    public void MergeRebuilt_StoredWinsWhereItLanded()
    {
        // Another copy marked "milk" Done; the buffer still says To do. The stored entry was relocated there.
        var merged = LineFunctionRemap.MergeRebuilt([NONE, DONE, NONE], [false, true, false], [NONE, TODO, NONE], ["bread", "milk", "eggs"]);

        Assert.Equal([NONE, DONE, NONE], merged);
    }

    [Fact]
    public void MergeRebuilt_RelocatedOntoTheWrongCopy_TakesTheDiffsCopy()
    {
        var merged = LineFunctionRemap.MergeRebuilt(
            [NONE, NONE, TODO, NONE, NONE], [false, false, true, false, false], [NONE, NONE, NONE, NONE, TODO], ["x", "a", "x", "b", "x"]);

        Assert.Equal([NONE, NONE, NONE, NONE, TODO], merged);
    }

    [Fact]
    public void MergeRebuilt_DroppedEntry_FilledFromTheDiff()
    {
        var merged = LineFunctionRemap.MergeRebuilt([NONE, DONE], null, [TODO, NONE], ["a", "b"]);

        Assert.Equal([TODO, DONE], merged);
        Assert.Null(LineFunctionRemap.MergeRebuilt(null, null, [NONE, NONE], ["a", "b"]));
    }

    [Fact]
    public void NearestUnclaimed_ClaimsNearestThenSkipsClaimed()
    {
        NearestUnclaimed picker = new([1, 4, 6, 9]);
        var claimed = new bool[10];
        claimed[6] = true;   // taken by another list

        Assert.Equal(4, picker.Claim(5, claimed));
        Assert.Equal(1, picker.Claim(5, claimed));   // 6 is taken; 1 and 9 are both 4 away, and a tie goes to the lower
        Assert.Equal(9, picker.Claim(5, claimed));
        Assert.Equal(-1, picker.Claim(5, claimed));
    }
}
