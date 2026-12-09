using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The Effects page: how long the whole-video fades take, a transition at one join or every join (a video only), and
/// words and drawings animated; each one undo step, each in Changes and removable on its own.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task Transitions_PickedPerJoin_OrForEveryJoin_ShortenTheResult_AndAreListedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Assert.False(editor.CanUseTransitions);
            Mark(editor, 800, 1_000);
            editor.CutSelectionCommand.Execute(null);
            Mark(editor, 2_000, 2_200);
            editor.CutSelectionCommand.Execute(null);
            Assert.Equal(2, editor.Joins.Count);
            Assert.True(editor.CanUseTransitions);
            var before = editor.Edits!.ResultDurationMs;

            editor.TransitionSeconds = 0.3;
            editor.SelectedJoin = editor.Joins[1];
            editor.SetTransitionCommand.Execute(TransitionKind.DipToBlack);

            Assert.Equal([new JoinTransition(2_200, TransitionKind.DipToBlack, 300)], editor.Edits!.Transitions);
            Assert.Equal(before - 300, editor.Edits!.ResultDurationMs);
            Assert.Equal(2_200, editor.SelectedJoin!.AtMs);
            Assert.EndsWith("Dip to black", editor.SelectedJoin.Label, StringComparison.Ordinal);
            var change = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Transition);
            Assert.Equal("Dip to black", change.Title);

            editor.SetAllTransitionsCommand.Execute(TransitionKind.Crossfade);
            Assert.Equal(2, editor.Edits!.Transitions.Count);
            Assert.All(editor.Edits!.Transitions, transition => Assert.Equal(TransitionKind.Crossfade, transition.Kind));

            editor.RemoveChangeCommand.Execute(editor.Changes.First(change => change.Kind == EditorChangeKind.Transition));
            Assert.Single(editor.Edits!.Transitions);
            editor.UndoCommand.Execute(null);
            Assert.Equal(2, editor.Edits!.Transitions.Count);
        },
        mp4: true);

    [Fact]
    public Task Transition_OnASplit_NeedsNothingCut_AndItsXLeavesThePlainSplitAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var whole = editor.Edits!.ResultDurationMs;
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);

            // As a first-time user would: split where one moment should pass into the next, then pick the transition.
            var join = Assert.Single(editor.Joins);
            Assert.Equal(1_000, join.AtMs);
            Assert.True(editor.CanUseTransitions);
            editor.TransitionSeconds = 0.3;
            editor.SetTransitionCommand.Execute(TransitionKind.Crossfade);
            Assert.Equal([new JoinTransition(1_000, TransitionKind.Crossfade, 300)], editor.Edits!.Transitions);
            Assert.Equal(whole - 300, editor.Edits!.ResultDurationMs);

            // Its × in Changes takes just the transition back: the split stays, and nothing else is left of it.
            editor.RemoveChangeCommand.Execute(Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Transition));
            Assert.Empty(editor.Edits!.Transitions);
            Assert.Equal([1_000L], editor.Edits!.SplitPoints);
            Assert.Equal(whole, editor.Edits!.ResultDurationMs);
        },
        mp4: true);

    [Fact]
    public Task Transitions_AreNotOfferedForAScreenRecordingAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Mark(editor, 800, 1_000);
            editor.CutSelectionCommand.Execute(null);

            Assert.False(editor.CanUseTransitions);
            Assert.StartsWith("Transitions need a video", editor.TransitionsHelpText, StringComparison.Ordinal);
        });

    [Fact]
    public Task FadeLength_SliderSetsHowLongTheFadesTake_AsOneStepAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.FadeIn = true;

            editor.FadeSeconds = 0.5;
            editor.FadeSeconds = 0.75;

            Assert.Equal(750, editor.Edits!.Looks.FadeMs);
            Assert.Equal("0.8 s", editor.FadeLengthText.Replace(',', '.'));
            editor.UndoCommand.Execute(null);
            Assert.Equal(PictureLooks.FADE_MS, editor.Edits!.Looks.FadeMs);
            Assert.True(editor.Edits!.Looks.FadeIn);
        });

    [Fact]
    public Task Animate_AllWordsAndDrawings_OrTheSelectedOne_AndChangesSaysSoAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Assert.False(editor.CanAnimate);
            Mark(editor, 500, 2_000);
            editor.NewCaptionText = "Look here";
            editor.AddCaptionCommand.Execute(null);
            editor.DeselectLookCommand.Execute(null);
            editor.StartBoxCommand.Execute(null);
            editor.AddDrawn(new PictureRect(0.5, 0.1, 0.2, 0.2), ArrowTip.BottomRight);
            editor.DeselectLookCommand.Execute(null);
            Assert.True(editor.CanAnimate);

            editor.AnimateCommand.Execute(LookAnimation.Fade);
            Assert.All(editor.Edits!.Looks.Captions, caption => Assert.Equal(LookAnimation.Fade, caption.Motion.Kind));
            Assert.All(editor.Edits!.Looks.Marks, mark => Assert.Equal(LookAnimation.Fade, mark.Motion.Kind));
            Assert.EndsWith("fades in and out", editor.Changes.Single(change => change.Kind == EditorChangeKind.Text).Detail, StringComparison.Ordinal);

            editor.SelectedLookId = editor.Edits!.Looks.Marks[0].Id;
            editor.AnimateCommand.Execute(LookAnimation.Pop);
            Assert.Equal(LookAnimation.Pop, editor.Edits!.Looks.Marks[0].Motion.Kind);
            Assert.Equal(LookAnimation.Fade, editor.Edits!.Looks.Captions[0].Motion.Kind);

            // Mid-way through coming on, the preview draws it part way.
            var shown = editor.Edits!.Looks.Captions[0].Shown;
            var poses = LookPoses.For(editor.Edits!, editor.Edits!.ToResultMs(shown.StartMs + 100));
            Assert.InRange(poses!(editor.Edits!.Looks.Captions[0].Id).Alpha, 0.1, 0.4);
        });
}
