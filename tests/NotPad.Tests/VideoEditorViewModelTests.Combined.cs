using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Every kind of change made together, as one person would: each Changes × takes back exactly its own change and leaves
/// no trace, Undo walks back through all of it and Redo forward again, and the readouts stay right when a speed-up and a
/// cut overlap.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task EveryKindOfChange_EachXRemovesOnlyItself_AndUndoRedoWalkThroughAllOfItAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            MakeEveryKindOfChange(editor);
            var made = editor.Changes.Select(Describe).ToList();
            var kinds = editor.Changes.Select(change => change.Kind).Distinct().ToList();
            // Transitions, music, voice-overs and aiming a phone's frame need a video (MP4), and clips a place to keep them;
            // this is a screen recording, so they have their own tests.
            Assert.Equal(
                Enum.GetValues<EditorChangeKind>()
                    .Where(kind => kind is not (EditorChangeKind.Transition or EditorChangeKind.Music or EditorChangeKind.Clip or EditorChangeKind.Voice or EditorChangeKind.FrameAim))
                    .Order(),
                kinds.Order());

            // Removed from the middle of the list each time, so no change relies on those before it going first.
            var steps = 0;
            while (editor.Changes.Count > 0)
            {
                var before = editor.Changes.ToList();
                var removing = before[before.Count / 2];
                editor.RemoveChangeCommand.Execute(removing);
                steps++;

                // A cut brought back or a split joined makes the parts either side one part, which plays in one place:
                // a move of one of them goes with it. Nothing else may go.
                var joinsParts = removing.Kind is EditorChangeKind.Cut or EditorChangeKind.Split;
                var movesGone = before.Count(change => change.Kind == EditorChangeKind.MovedPart)
                    - editor.Changes.Count(change => change.Kind == EditorChangeKind.MovedPart);
                var expectedCount = before.Count - 1 - (joinsParts ? movesGone : 0);
                Assert.True(editor.Changes.Count == expectedCount, $"Removing {Describe(removing)} left {string.Join(" | ", editor.Changes.Select(Describe))}.");
                Assert.Equal(
                    before.Count(change => change.Kind == removing.Kind) - 1,
                    editor.Changes.Count(change => change.Kind == removing.Kind));
                Assert.Equal(string.Empty, editor.ErrorText);
            }

            Assert.False(editor.Edits!.HasChanges);
            Assert.True(editor.Edits.IsSameEdit(EditDecisionList.Whole(DURATION_MS)), "Nothing of any change is left behind.");

            for (var step = 0; step < steps; step++)
            {
                editor.UndoCommand.Execute(null);
            }

            Assert.Equal(made, editor.Changes.Select(Describe));
            for (var step = 0; step < steps; step++)
            {
                editor.RedoCommand.Execute(null);
            }

            Assert.Empty(editor.Changes);
        },
        mp4: true);

    [Fact]
    public Task SpeedUp_WithACutInside_SaysTheRightLengths_AndShowsWhereThePlayheadFallsInTheResultAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 500, 2_500);
        editor.SpeedUpSelectionCommand.Execute(2d);
        editor.ClearMarksCommand.Execute(null);

        // Nothing removed, but the result's clock already differs from the recording's.
        editor.SeekTo(2_500);
        Assert.True(editor.ShowRecordingPosition);
        Assert.Equal(("0:01.5", "0:02.5 in recording"), (editor.PositionText, editor.RecordingPositionText));

        Mark(editor, 1_000, 1_400);
        editor.CutSelectionCommand.Execute(null);

        var speed = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.SpedUp);
        Assert.EndsWith("now 0.8 s", speed.Detail, StringComparison.Ordinal);
        Assert.Equal("1 cut · 0.4 s removed", editor.CutsSummaryText);
    });

    [Fact]
    public Task Changes_OfAStretchThatIsAllCut_SayItIsInARemovedPart_AndTextPastTheVideoGoesOnBlackAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));
        Mark(editor, 1_000, 1_500);
        editor.MutePartCommand.Execute(null);
        Mark(editor, 2_000, 2_600);
        editor.NewCaptionText = "Gone";
        editor.AddCaptionCommand.Execute(null);
        editor.DeselectLookCommand.Execute(null);
        Mark(editor, 800, 1_700);
        editor.CutSelectionCommand.Execute(null);
        Mark(editor, 1_900, 2_200);
        editor.CutSelectionCommand.Execute(null);
        editor.ClearMarksCommand.Execute(null);

        var muted = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Muted);
        Assert.EndsWith(VideoEditorViewModel.IN_REMOVED_PART_SUFFIX, muted.Detail, StringComparison.Ordinal);
        var text = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Text);
        Assert.DoesNotContain(VideoEditorViewModel.IN_REMOVED_PART_SUFFIX, text.Detail, StringComparison.Ordinal);

        // The text stays at 2.0–2.6 s on the timeline, as CapCut keeps it: the cuts left 1.8 s of video, so the result
        // goes on black under it to 2.6 s, and Changes says so. Going to it puts the playhead there, past the video.
        Assert.Equal((1_800L, 2_600L), (editor.Edits!.VideoDurationMs, editor.Edits!.ResultDurationMs));
        Assert.Equal(new TimeRange(2_000, 2_600), editor.Edits!.Looks.Captions.Single().Shown);
        Assert.EndsWith(VideoEditorViewModel.PAST_VIDEO_END_SUFFIX, text.Detail, StringComparison.Ordinal);
        editor.SeekTo(0);
        editor.JumpToChangeCommand.Execute(text);
        Assert.Equal(2_000, editor.PlayheadResultMs);
        Assert.True(editor.IsPastVideoEnd);
        Assert.Equal(editor.Edits!.Looks.Captions.Single().Id, editor.SelectedLookId);
    });

    [Fact]
    public Task LaneMenu_OnASpedUpPart_OffersNormalSpeed_WhichTakesBackThatSpeedUpOnlyAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 500, 1_000);
        editor.SpeedUpSelectionCommand.Execute(2d);
        Mark(editor, 2_000, 2_500);
        editor.SpeedUpSelectionCommand.Execute(8d);
        editor.ClearMarksCommand.Execute(null);

        editor.OpenMenuAt(1_500, 10);
        Assert.False(editor.MenuOnSpedUp);
        Assert.False(editor.NormalSpeedHereCommand.CanExecute(null));

        editor.OpenMenuAt(2_200, 10);
        Assert.True(editor.MenuOnSpedUp);
        editor.NormalSpeedHereCommand.Execute(null);
        Assert.Equal([new SpeedRange(new TimeRange(500, 1_000), 2)], editor.Edits!.SpedUp);
    });

    [Fact]
    public Task Hints_SayWhereTheToolsAre_InTheTimelineToolbarAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.Contains("Split and Delete are in the toolbar", editor.HintText, StringComparison.Ordinal);
        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        Assert.Contains("then press Delete", editor.HintText, StringComparison.Ordinal);
        Mark(editor, 200, 600);
        Assert.StartsWith("Press Delete to remove the selection", editor.HintText, StringComparison.Ordinal);
    });

    [Fact]
    public Task ManyEdits_StayQuickToMake_AndToUndoAndRedoAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        for (var index = 0; index < 100; index++)
        {
            var at = 20 + (index * 29);
            Mark(editor, at, at + 4);
            editor.CutSelectionCommand.Execute(null);
            Mark(editor, at + 8, at + 14);
            editor.SpeedUpSelectionCommand.Execute(2d);
            Mark(editor, at + 15, at + 20);
            editor.MutePartCommand.Execute(null);
            editor.NewCaptionText = "Words " + index;
            editor.AddCaptionCommand.Execute(null);
            editor.AddHiddenArea(new PictureRect(0.1, 0.1, 0.2, 0.2));
            editor.DeselectLookCommand.Execute(null);
        }

        // About a millisecond an edit here: the bound is only there to catch an edit that grows with every one before it.
        Assert.Equal(500, editor.Changes.Count);
        Assert.True(clock.ElapsedMilliseconds < 15_000, $"500 edits took {clock.ElapsedMilliseconds} ms.");
        clock.Restart();
        editor.UndoCommand.Execute(null);
        editor.RedoCommand.Execute(null);
        Assert.True(clock.ElapsedMilliseconds < 1_000, $"Undo and redo took {clock.ElapsedMilliseconds} ms.");
    });

    [Fact]
    public void PreviewSound_IsCleanedUpWithTheFiltersASaveUses_AfterTheSpeed()
    {
        var arguments = Mp4Playback.AudioArguments("in.mp4", new TimeRange(0, 1_000), 48_000, 2, 2, new SoundCleanup(ReduceNoise: true, EvenVolume: true));

        var filters = arguments[arguments.ToList().IndexOf("-af") + 1];
        Assert.Equal(string.Join(',', Mp4Cutter.AtempoChain(2), Mp4Cutter.NOISE_FILTER, Mp4Cutter.EVEN_VOLUME_FILTER), filters);
        Assert.DoesNotContain("-af", Mp4Playback.AudioArguments("in.mp4", new TimeRange(0, 1_000), 48_000, 2));
    }

    [Fact]
    public async Task PreviewSound_CleanedUpAndSpedUp_StillDecodesTheSpansWholeLengthAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "clip.mp4");
            await TestFfmpeg.MakeClipAsync(source, 4, 160, 120, 30, withAudio: true, fragmented: false, CancellationToken.None);
            var span = new TimeRange(500, 3_500);
            using MemoryStream pcm = new();

            var run = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                Mp4Playback.AudioArguments(source, span, 48_000, 2, 2, new SoundCleanup(ReduceNoise: true, EvenVolume: true)),
                TimeSpan.FromMinutes(1),
                pcm,
                FfmpegProcess.DEFAULT_STDERR_TAIL_CHARS,
                CancellationToken.None);

            Assert.True(run.Succeeded, run.StderrTail);
            var expected = Mp4Playback.AudioBytesFor(span.LengthMs / 2d, 48_000, 2);
            Assert.InRange(pcm.Length, expected * 9 / 10, expected);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    /// <summary>One of every kind of change the Changes panel lists, overlapping in time where they can.</summary>
    private static void MakeEveryKindOfChange(VideoEditorViewModel editor)
    {
        editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));

        // A track hidden and one muted from their headers.
        editor.SetTrackSilenced(SequenceTrackKind.Effects, true);
        editor.SetTrackSilenced(SequenceTrackKind.RecordingSound, true);
        editor.TrimEnds(200, 2_900);
        Mark(editor, 1_000, 1_200);
        editor.CutSelectionCommand.Execute(null);
        Mark(editor, 2_000, 2_400);
        editor.MutePartCommand.Execute(null);
        Mark(editor, 300, 1_600);
        editor.SpeedUpSelectionCommand.Execute(4d);
        editor.ClearMarksCommand.Execute(null);
        editor.SeekTo(1_500);
        editor.SplitAtPlayheadCommand.Execute(null);

        editor.AddHiddenArea(new PictureRect(0.1, 0.1, 0.3, 0.3));
        editor.DeselectLookCommand.Execute(null);
        editor.SetCrop(new PictureRect(0, 0, 0.75, 0.75));
        Mark(editor, 900, 2_100);
        editor.NewCaptionText = "Look here";
        editor.AddCaptionCommand.Execute(null);
        editor.DeselectLookCommand.Execute(null);
        editor.StartArrowCommand.Execute(null);
        editor.AddDrawn(new PictureRect(0.2, 0.2, 0.3, 0.3), ArrowTip.TopLeft);
        editor.DeselectLookCommand.Execute(null);
        editor.StartBoxCommand.Execute(null);
        editor.AddDrawn(new PictureRect(0.5, 0.1, 0.2, 0.2), ArrowTip.BottomRight);
        editor.DeselectLookCommand.Execute(null);
        Mark(editor, 1_300, 2_500);
        editor.StartZoomCommand.Execute(null);
        editor.AddDrawn(new PictureRect(0.4, 0.4, 0.2, 0.2), ArrowTip.BottomRight);
        editor.DeselectLookCommand.Execute(null);
        editor.ClearMarksCommand.Execute(null);
        editor.FadeIn = true;
        editor.FadeOut = true;
        editor.ReduceNoise = true;
        editor.EvenVolume = true;
        Mark(editor, 2_500, 2_800);
        editor.LouderCommand.Execute(null);
        editor.ClearMarksCommand.Execute(null);
        editor.SeekTo(1_600);
        editor.FadeSoundInCommand.Execute(300L);
        editor.FadeSoundOutCommand.Execute(300L);
        editor.SeekTo(2_600);
        editor.MovePartEarlierCommand.Execute(null);
    }

    private static string Describe(EditorChange change) => $"{change.Kind} {change.StartMs}-{change.EndMs} {change.Title}: {change.Detail}";
}
