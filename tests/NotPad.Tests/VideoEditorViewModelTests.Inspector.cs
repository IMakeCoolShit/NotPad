using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Inspector;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The Inspector: what it shows follows the timeline's selection (the project when nothing is), with that subject's
/// tabs, the last tab shown remembered for each kind, and its × and Remove acting on the selection.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public void Inspector_EachSubject_HasItsTabs_TheFirstShownToStartWith()
    {
        Dictionary<InspectorSubject, InspectorTab[]> expected = new()
        {
            [InspectorSubject.Project] = [InspectorTab.Video, InspectorTab.Audio],
            [InspectorSubject.VideoClip] = [InspectorTab.Video, InspectorTab.Audio, InspectorTab.Speed],
            [InspectorSubject.SoundClip] = [InspectorTab.Audio],
            [InspectorSubject.Text] = [InspectorTab.Text, InspectorTab.Animation, InspectorTab.Timing],
            [InspectorSubject.HiddenArea] = [InspectorTab.Effect, InspectorTab.Timing],
            [InspectorSubject.Drawing] = [InspectorTab.Effect, InspectorTab.Animation, InspectorTab.Timing],
            [InspectorSubject.Zoom] = [InspectorTab.Effect, InspectorTab.Timing],
            [InspectorSubject.Transition] = [InspectorTab.Transition],
            [InspectorSubject.Music] = [InspectorTab.Audio],
            [InspectorSubject.Voice] = [InspectorTab.Audio],
            [InspectorSubject.FrameKeyframe] = [InspectorTab.Frame],
        };

        Assert.Equal(Enum.GetValues<InspectorSubject>().Length, expected.Count);
        foreach (var (subject, tabs) in expected)
        {
            Assert.Equal(tabs, InspectorViewModel.TabsFor(subject).Select(tab => tab.Value));
        }
    }

    [Fact]
    public Task Inspector_FollowsTheSelection_RemembersTheTab_AndClosesToTheProjectAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            var inspector = editor.Inspector;
            var timeline = editor.Timeline;
            Assert.Equal((InspectorSubject.Project, "Project"), (inspector.Subject, inspector.Title));

            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Clips[1]);
            Assert.Equal(InspectorSubject.VideoClip, inspector.Subject);
            Assert.Equal("Video clip · Recording 1 · 1.0 s", inspector.Title);
            Assert.Equal(InspectorTab.Video, inspector.SelectedTab);
            inspector.SelectedTab = InspectorTab.Speed;

            timeline.Select(timeline.TrackOf(SequenceTrackKind.RecordingSound).Clips[0]);
            Assert.Equal((InspectorSubject.SoundClip, InspectorTab.Audio), (inspector.Subject, inspector.SelectedTab));

            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Clips[0]);
            Assert.Equal(InspectorTab.Speed, inspector.SelectedTab);

            timeline.OpenInInspectorCommand.Execute(timeline.TrackOf(SequenceTrackKind.Video).Clips[1]);
            Assert.False(inspector.IsOpenOnNarrow);
            Assert.True(inspector.ShowsSpeed);

            // On a narrow window the Inspector is a drawer, which a double-click opens.
            editor.IsNarrowLayout = true;
            timeline.OpenInInspectorCommand.Execute(timeline.TrackOf(SequenceTrackKind.Video).Clips[2]);
            Assert.True(inspector.IsOpenOnNarrow);
            Assert.Equal(new TimeRange(2_000, 3_000), timeline.SelectedClip?.Part?.Source);

            inspector.CloseCommand.Execute(null);
            Assert.Equal(InspectorSubject.Project, inspector.Subject);
            Assert.False(inspector.IsOpenOnNarrow);
            Assert.Null(timeline.SelectedClip);
            Assert.False(inspector.RemoveCommand.CanExecute(null));
        });

    [Fact]
    public Task Inspector_Remove_TakesTheSelectedLookAwayAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Assert.True(editor.AddCaptionAt(CaptionCard.LowerThird, new TimeRange(0, 1_000)));
            var inspector = editor.Inspector;
            Assert.Equal((InspectorSubject.Text, InspectorTab.Text), (inspector.Subject, inspector.SelectedTab));

            inspector.RemoveCommand.Execute(null);

            Assert.Empty(editor.Edits!.Looks.Captions);
            Assert.Equal(InspectorSubject.Project, inspector.Subject);
        });

    [Fact]
    public Task Inspector_ACutsTransition_IsItsSubjectAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_500);
            editor.SplitAtPlayheadCommand.Execute(null);

            editor.Timeline.SelectCut(editor.Timeline.Layout.Cuts[0]);

            Assert.Equal((InspectorSubject.Transition, InspectorTab.Transition), (editor.Inspector.Subject, editor.Inspector.SelectedTab));
            Assert.StartsWith("Transition · Cut", editor.Inspector.Title, StringComparison.Ordinal);
        });
}
