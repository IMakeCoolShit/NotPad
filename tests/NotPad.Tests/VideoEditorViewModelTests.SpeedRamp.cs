using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// "Ease in and out" as major editors have it: a property of the selected clip's speed, applied at once, one undo step,
/// said on the clip's speed row in Changes, and kept when the clip gets another speed.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task EaseInAndOut_OnAClipAlreadySpedUp_AppliesAtOnce_AsOneUndoStep_ListedInChangesAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        SplitInThree(editor);
        editor.SelectPartAt(1_500);
        Assert.False(editor.CanEaseSpeed);
        Assert.False(editor.SelectionSpeedEased);

        editor.SpeedUpSelectionCommand.Execute(4d);
        Assert.True(editor.CanEaseSpeed);
        var plain = editor.Edits!.ResultDurationMs;

        editor.SelectionSpeedEased = true;

        Assert.True(editor.SelectionSpeedEased);
        Assert.Equal([new SpeedRange(new TimeRange(1_000, 2_000), 4, Ramp: true)], editor.Edits!.SpedUp);
        Assert.True(editor.Edits.ResultDurationMs > plain, "A ramp plays its ends slower, so the result is longer.");
        var speed = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.SpedUp);
        Assert.EndsWith(VideoEditorViewModel.RAMP_DETAIL_SUFFIX, speed.Detail, StringComparison.Ordinal);
        Assert.Contains(VideoEditorViewModel.EASED_TITLE, editor.UndoToolTip, StringComparison.Ordinal);

        editor.UndoCommand.Execute(null);
        Assert.DoesNotContain(VideoEditorViewModel.RAMP_DETAIL_SUFFIX, Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.SpedUp).Detail, StringComparison.Ordinal);
        Assert.False(editor.SelectionSpeedEased);
        Assert.Equal([new SpeedRange(new TimeRange(1_000, 2_000), 4)], editor.Edits!.SpedUp);
        editor.RedoCommand.Execute(null);
        Assert.True(editor.SelectionSpeedEased);
    });

    [Fact]
    public Task EaseInAndOut_StaysWithTheClip_WhenItGetsAnotherSpeed_AndUntickingTakesOnlyTheEaseAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        SplitInThree(editor);
        editor.SelectPartAt(1_500);
        editor.SpeedUpSelectionCommand.Execute(2d);
        editor.SelectionSpeedEased = true;

        editor.SpeedUpSelectionCommand.Execute(8d);
        Assert.Equal([new SpeedRange(new TimeRange(1_000, 2_000), 8, Ramp: true)], editor.Edits!.SpedUp);

        // Another clip sped up later is not eased: the box belongs to each clip.
        editor.SelectPartAt(2_500);
        Assert.False(editor.SelectionSpeedEased);
        editor.SpeedUpSelectionCommand.Execute(2d);
        Assert.False(editor.SelectionSpeedEased);
        Assert.Contains(new SpeedRange(new TimeRange(2_000, DURATION_MS), 2), editor.Edits!.SpedUp);

        editor.SelectPartAt(1_500);
        Assert.True(editor.SelectionSpeedEased);
        editor.SelectionSpeedEased = false;
        Assert.Contains(new SpeedRange(new TimeRange(1_000, 2_000), 8), editor.Edits!.SpedUp);
        Assert.All(editor.Edits.SpedUp, speed => Assert.False(speed.Ramp));
    });

    [Fact]
    public Task EaseInAndOut_OnAClipAtNormalSpeed_IsRefused_AndTheBoxSaysWhyAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        SplitInThree(editor);
        editor.SelectPartAt(1_500);

        editor.SelectionSpeedEased = true;

        Assert.False(editor.SelectionSpeedEased);
        Assert.False(editor.CanEaseSpeed);
        Assert.Empty(editor.Edits!.SpedUp);
        Assert.Contains("Pick a speed", editor.EaseSpeedToolTip, StringComparison.Ordinal);
    });

    [Fact]
    public Task SpeedTab_MarksTheSpeedTheSelectedClipPlaysAt_AsMajorEditorsDoAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        SplitInThree(editor);
        editor.SelectPartAt(1_500);
        Assert.Equal(1, editor.SelectionSpeedFactor);
        Assert.DoesNotContain(editor.ClipSpeedChoices, choice => choice.IsCurrent);

        editor.SpeedUpSelectionCommand.Execute(4d);
        Assert.Equal(4d, Assert.Single(editor.ClipSpeedChoices, choice => choice.IsCurrent).Value);

        // Another clip shows its own speed, and the buttons are told so; a selection across two speeds marks none.
        List<string?> raised = [];
        editor.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        editor.SelectPartAt(2_500);
        Assert.Contains(nameof(editor.ClipSpeedChoices), raised);
        Assert.DoesNotContain(editor.ClipSpeedChoices, choice => choice.IsCurrent);
        editor.SpeedUpSelectionCommand.Execute(0.5);
        Assert.Equal(0.5, Assert.Single(editor.ClipSpeedChoices, choice => choice.IsCurrent).Value);
        Mark(editor, 1_500, 2_500);
        Assert.Null(editor.SelectionSpeedFactor);
        Assert.DoesNotContain(editor.ClipSpeedChoices, choice => choice.IsCurrent);
    });

    [Fact]
    public void WithSpeedRamp_ChangesOnlyTheEase_OfTheSpeedsItTouches()
    {
        var edits = EditDecisionList.Whole(10_000).SpeedUp(1_000, 3_000, 2).SpeedUp(5_000, 7_000, 0.5);

        var eased = edits.WithSpeedRamp(1_500, 2_000, ramp: true);

        Assert.Equal([new SpeedRange(new TimeRange(1_000, 3_000), 2, Ramp: true), new SpeedRange(new TimeRange(5_000, 7_000), 0.5)], eased.SpedUp);
        Assert.Same(eased, eased.WithSpeedRamp(1_000, 3_000, ramp: true));
        Assert.Same(edits, edits.WithSpeedRamp(3_000, 5_000, ramp: true));
        Assert.True(eased.WithSpeedRamp(0, 10_000, ramp: false).IsSameEdit(edits));
    }

    private static void SplitInThree(VideoEditorViewModel editor)
    {
        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        editor.SeekTo(2_000);
        editor.SplitAtPlayheadCommand.Execute(null);
    }
}
