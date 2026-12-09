using Avalonia.Headless;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Models;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels;
using NotPad.ViewModels.Media;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The recording editor's view model against fakes: marks, trim and cut as undoable steps, the preview showing only the
/// latest moment asked for, playback skipping cuts, and saving (name, progress, failure, cancel) leaving the edit intact.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    private const int EDGE = 16;
    private const long DURATION_MS = 3000;
    private const string SOURCE_NAME = "Recording 1";
    private const long SOURCE_BYTES = 3_000_000;

    /// <summary>How far the test clock moves per playback tick: thirty steps cover the clip.</summary>
    private const int PLAY_STEP_MS = 100;

    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task Load_ShowsTheFirstFrameAndTheWholeRecordingAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        Assert.NotNull(editor.Preview);
        Assert.Equal(DURATION_MS, editor.DurationMs);
        Assert.True(editor.Edits!.IsUnchanged);
        Assert.False(editor.CanSave);
        Assert.False(editor.HasUnsavedEdits);
    });

    [Fact]
    public Task Load_SourceGone_SaysSoInsteadOfADialogAsync() => RunAsync(async (editor, service) =>
    {
        service.OpenFailure = RecordingEditService.SOURCE_MISSING_MESSAGE;

        await editor.LoadCommand.ExecuteAsync(null);

        Assert.Equal(RecordingEditService.SOURCE_MISSING_MESSAGE, editor.LoadFailureText);
        Assert.False(editor.MarkInCommand.CanExecute(null));
        Assert.Null(editor.Edits);
    });

    [Fact]
    public Task MarkInAndOut_ThenCut_ShrinksTheResultAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        Mark(editor, 1000, 2000);
        editor.CutSelectionCommand.Execute(null);

        Assert.Equal(2000, editor.Edits!.ResultDurationMs);
        Assert.Equal([new TimeRange(0, 1000), new TimeRange(2000, DURATION_MS)], editor.KeptRanges);
        Assert.False(editor.HasSelection);
        Assert.True(editor.CanSave);
        Assert.True(editor.HasUnsavedEdits);
    });

    [Fact]
    public Task CloseAndPlayLabels_FollowTheEditAndPlaybackAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.Equal(("Close", "Play"), (editor.CloseText, editor.PlayText));

        Mark(editor, 1000, 2000);
        editor.CutSelectionCommand.Execute(null);
        editor.TogglePlayCommand.Execute(null);
        Assert.Equal(("Cancel", "Pause"), (editor.CloseText, editor.PlayText));

        editor.TogglePlayCommand.Execute(null);
        editor.UndoCommand.Execute(null);
        Assert.Equal(("Close", "Play"), (editor.CloseText, editor.PlayText));
    });

    [Fact]
    public Task Times_ShowTenthsOfASecondAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        Mark(editor, 250, 1_450);
        editor.TrimToSelectionCommand.Execute(null);
        editor.SeekTo(1_234);

        // The clock reads the timeline: 1.234 s into the recording is 0.984 s into the trimmed video.
        Assert.Equal("0:00.9", editor.PositionText);
        Assert.StartsWith("Result 0:01.2 of ", editor.ResultDurationText, StringComparison.Ordinal);
    });

    [Fact]
    public Task Trim_ThenUndo_Restores_ThenRedo_ReappliesAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        Mark(editor, 500, 1500);
        editor.TrimToSelectionCommand.Execute(null);
        Assert.Equal([new TimeRange(500, 1500)], editor.KeptRanges);

        editor.UndoCommand.Execute(null);
        Assert.True(editor.Edits!.IsUnchanged);
        Assert.True(editor.CanRedo);

        editor.RedoCommand.Execute(null);
        Assert.Equal([new TimeRange(500, 1500)], editor.KeptRanges);
        Assert.False(editor.CanRedo);
    });

    [Fact]
    public Task Cut_Everything_SaysWhyAndKeepsTheEditAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        Mark(editor, 0, DURATION_MS);
        editor.CutSelectionCommand.Execute(null);

        Assert.Equal(EditDecisionList.NOTHING_LEFT_MESSAGE, editor.ErrorText);
        Assert.True(editor.Edits!.IsUnchanged);
        Assert.False(editor.CanUndo);
    });

    [Fact]
    public Task Cut_InsideAPartAlreadyCut_AddsNoUndoStepAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 1000, 2000);
        editor.CutSelectionCommand.Execute(null);

        Mark(editor, 1200, 1800);
        editor.CutSelectionCommand.Execute(null);
        editor.UndoCommand.Execute(null);

        Assert.True(editor.Edits!.IsUnchanged);
        Assert.False(editor.CanUndo);
    });

    [Fact]
    public Task Trim_TooShortToSave_SaysWhySaveIsOffAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        Mark(editor, 1000, 1100);
        editor.TrimToSelectionCommand.Execute(null);

        Assert.False(editor.CanSave);
        Assert.Equal(EditDecisionList.TOO_SHORT_MESSAGE, editor.HintText);

        editor.UndoCommand.Execute(null);
        Assert.NotEqual(EditDecisionList.TOO_SHORT_MESSAGE, editor.HintText);
    });

    [Fact]
    public Task MarkIn_AfterTheOutMark_DropsTheOutMarkAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        editor.SeekTo(1000);
        editor.MarkOutCommand.Execute(null);
        editor.SeekTo(2000);
        editor.MarkInCommand.Execute(null);

        Assert.Equal(2000, editor.InMs);
        Assert.Null(editor.OutMs);
        Assert.False(editor.CutSelectionCommand.CanExecute(null));
    });

    [Fact]
    public Task Save_PassesTheEditAndAnEditedName_ThenReportsItAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        var savedRaised = false;
        editor.Saved += (_, _) => savedRaised = true;

        Mark(editor, 1000, 2000);
        editor.CutSelectionCommand.Execute(null);
        await editor.SaveCommand.ExecuteAsync(null);

        var call = Assert.Single(service.Saves);
        Assert.Equal(SOURCE_NAME + " (edited)", call.Name);
        Assert.Equal(editor.Edits, call.Edits);
        Assert.True(savedRaised);
        Assert.Equal(call.Name, Assert.Single(service.Added).DisplayName);
        Assert.False(editor.HasUnsavedEdits);
        Assert.False(editor.IsSaving);
    });

    [Fact]
    public Task Save_NameAlreadyTaken_UsesTheNextNumberAsync() => RunAsync(
        async (editor, service) =>
        {
            await LoadAsync(editor);
            Mark(editor, 0, 1000);
            editor.CutSelectionCommand.Execute(null);

            await editor.SaveCommand.ExecuteAsync(null);

            Assert.Equal(SOURCE_NAME + " (edited 2)", Assert.Single(service.Saves).Name);
        },
        existingNames: [SOURCE_NAME, SOURCE_NAME + " (edited)"]);

    [Fact]
    public Task Save_TileCouldNotBeAdded_DoesNotOfferToSaveAgainAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        service.FailAdding = true;
        Mark(editor, 0, 1000);
        editor.CutSelectionCommand.Execute(null);

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Single(service.Saves);
        Assert.False(editor.CanSave);
        Assert.False(editor.SaveCommand.CanExecute(null));
        Assert.Single(service.Dialogs.Errors);
    });

    [Fact]
    public Task Save_TwoEditorsAtOnce_GetDifferentNamesAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        service.HoldSave = new TaskCompletionSource();
        Mark(editor, 0, 1000);
        editor.CutSelectionCommand.Execute(null);
        var firstSave = editor.SaveCommand.ExecuteAsync(null);
        await TestWait.UntilAsync(() => service.Saves.Count == 1);

        using VideoEditorViewModel other = new(
            new Attachment { DisplayName = SOURCE_NAME, Kind = AttachmentKind.Recording, FileName = "source.nxrec" },
            Guid.NewGuid(),
            service,
            new SkiaImageCodec(),
            _ => Task.CompletedTask,
            () => [SOURCE_NAME],
            service.Dialogs,
            NullLogSink.Instance);
        await LoadAsync(other);
        Mark(other, 0, 1000);
        other.CutSelectionCommand.Execute(null);
        var secondSave = other.SaveCommand.ExecuteAsync(null);
        await TestWait.UntilAsync(() => service.Saves.Count == 2);
        service.HoldSave.SetResult();
        await Task.WhenAll(firstSave, secondSave);

        Assert.Equal([SOURCE_NAME + " (edited)", SOURCE_NAME + " (edited 2)"], service.Saves.Select(call => call.Name));
    });

    [Fact]
    public Task Save_Refused_ShowsTheReasonAndKeepsTheEditAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        service.SaveFailure = RecordingEditService.NO_FFMPEG_MESSAGE;
        Mark(editor, 0, 1000);
        editor.CutSelectionCommand.Execute(null);

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal(RecordingEditService.NO_FFMPEG_MESSAGE, editor.ErrorText);
        Assert.Empty(service.Added);
        Assert.True(editor.HasUnsavedEdits);
        Assert.True(editor.CanSave);
    });

    [Fact]
    public Task Save_Cancelled_SaysNothingWasSavedAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        service.HoldSave = new TaskCompletionSource();
        Mark(editor, 0, 1000);
        editor.CutSelectionCommand.Execute(null);

        var save = editor.SaveCommand.ExecuteAsync(null);
        await TestWait.UntilAsync(() => service.Saves.Count == 1);
        Assert.True(editor.IsSaving);

        editor.CancelSaveCommand.Execute(null);
        await save;

        Assert.Equal(VideoEditorViewModel.CANCELLED_MESSAGE, editor.HintText);
        Assert.Empty(service.Added);
        Assert.False(editor.IsSaving);
        Assert.True(editor.HasUnsavedEdits);
    });

    [Fact]
    public Task ConfirmClose_WithUnsavedCuts_AsksAndHonoursKeepEditingAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Assert.True(await editor.ConfirmCloseAsync());   // nothing to lose yet: no question

        Mark(editor, 0, 1000);
        editor.CutSelectionCommand.Execute(null);

        Assert.False(await editor.ConfirmCloseAsync());
        Assert.Single(service.Dialogs.Confirms);
    });

    [Fact]
    public Task SeekBurst_ShowsOnlyTheLastMomentAskedForAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        service.Frames.Gate = new TaskCompletionSource();
        service.Frames.Requests.Clear();

        editor.SeekTo(100);   // starts a fetch, held at the gate
        editor.SeekTo(200);
        editor.SeekTo(300);
        editor.SeekTo(400);
        service.Frames.Gate.SetResult();
        await TestWait.UntilAsync(() => service.Frames.Requests.Count >= 2 && !service.Frames.IsFetching);

        // The ones in between were never fetched: one ran, then only the latest.
        Assert.Equal([100, 400], service.Frames.Requests);
        Assert.Equal(400, editor.PositionMs);
    });

    [Fact]
    public Task DamagedFrame_KeepsThePictureAndStillServesTheNextMomentAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        service.Frames.Gate = new TaskCompletionSource();
        service.Frames.DamagedAt = 100;
        service.Frames.Requests.Clear();
        var shown = editor.Preview;

        editor.SeekTo(100);   // a frame that fails its checksum, held at the gate
        editor.SeekTo(400);
        service.Frames.Gate.SetResult();
        await TestWait.UntilAsync(() => service.Frames.Requests.Count >= 2 && !ReferenceEquals(shown, editor.Preview));

        Assert.Equal([100, 400], service.Frames.Requests);
        Assert.NotNull(editor.Preview);
        Assert.NotSame(shown, editor.Preview);
    });

    [Fact]
    public Task Play_OverAStillPicture_FetchesItOnceAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        service.Frames.FrameSpanMs = DURATION_MS + 1;   // one picture for the whole recording, like a static screen
        service.Frames.Requests.Clear();

        editor.SeekTo(100);
        await PlayToTheEndAsync(editor, service);

        // Load already showed it; dozens of playback ticks never fetch or decode it again.
        Assert.Empty(service.Frames.Requests);
    });

    [Fact]
    public Task Play_JumpsOverACutAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Mark(editor, 300, 2700);
        editor.CutSelectionCommand.Execute(null);
        List<double> positions = [];
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VideoEditorViewModel.PositionMs))
            {
                positions.Add(editor.PositionMs);
            }
        };

        editor.SeekTo(150);
        await PlayToTheEndAsync(editor, service);

        Assert.Contains(positions, position => position >= 2700);
        Assert.DoesNotContain(positions, position => position > 400 && position < 2700);
        Assert.Equal(DURATION_MS, editor.PositionMs);
    });

    [Fact]
    public Task Play_ToATrimmedEnd_StopsOnTheLastKeptFrameAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        editor.TrimEnds(0, 2_000);

        editor.SeekTo(1_500);
        await PlayToTheEndAsync(editor, service);

        Assert.Equal(1_999, editor.PositionMs);
        Assert.False(editor.IsInCut);
    });

    [Fact]
    public Task NextEditPoint_ToATrimmedEnd_LandsOnTheLastKeptFrameAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.TrimEnds(0, 2_000);
        editor.SeekTo(1_500);

        editor.NextEditPointCommand.Execute(null);

        Assert.Equal(1_999, editor.PositionMs);
        Assert.False(editor.IsInCut);
    });

    [Fact]
    public Task Mp4Preview_CannotPlayButStepsAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);

            Assert.False(editor.CanPlay);
            Assert.False(editor.TogglePlayCommand.CanExecute(null));

            editor.StepForwardCommand.Execute(null);
            Assert.Equal(FakeFrameSource.STEP_MS, editor.PositionMs);
        },
        canPlay: false);

    [Fact]
    public Task Dispose_DisposesThePreviewSourceAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);

        editor.Dispose();

        Assert.True(service.Frames.Disposed);
        Assert.Null(editor.Preview);
    });

    [Fact]
    public Task TrimEnds_InThenOut_EachIsOneUndoStepAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        editor.TrimEnds(1_000, DURATION_MS);
        editor.TrimEnds(500, DURATION_MS);

        Assert.Equal([new TimeRange(500, DURATION_MS)], editor.KeptRanges);
        editor.UndoCommand.Execute(null);
        Assert.Equal([new TimeRange(1_000, DURATION_MS)], editor.KeptRanges);
        editor.UndoCommand.Execute(null);
        Assert.True(editor.Edits!.IsUnchanged);
    });

    [Fact]
    public Task Hint_FollowsTheMarksAndTheEditAsync() => RunAsync(async (editor, _) =>
    {
        Assert.Equal(string.Empty, editor.HintText);
        await LoadAsync(editor);
        var firstUse = editor.HintText;

        editor.SeekTo(1_000);
        editor.MarkInCommand.Execute(null);
        var markOut = editor.HintText;
        editor.SeekTo(2_000);
        editor.MarkOutCommand.Execute(null);
        var selected = editor.HintText;
        editor.CutSelectionCommand.Execute(null);

        Assert.Equal(4, new[] { firstUse, markOut, selected, editor.HintText }.Distinct().Count());
        Assert.Equal("Selection 0:01.0", SelectionAfter(editor, 1_000, 2_000));
        Assert.Equal(string.Empty, editor.ErrorText);
    });

    [Fact]
    public Task EditPoints_StopWhereTheTimelinesClipsMeet_AndJumpsGoAlongTheTimelineAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 1_000, 2_000);
        editor.CutSelectionCommand.Execute(null);
        editor.SeekTo(0);

        // The stops are where the timeline's clips meet: the cut is one stop, where the part after it starts.
        editor.NextEditPointCommand.Execute(null);
        Assert.Equal(2_000, editor.PositionMs);
        Assert.False(editor.IsInCut);
        editor.NextEditPointCommand.Execute(null);
        Assert.Equal(DURATION_MS, editor.PositionMs);
        editor.PreviousEditPointCommand.Execute(null);
        Assert.Equal(2_000, editor.PositionMs);
        editor.PreviousEditPointCommand.Execute(null);
        Assert.Equal(0, editor.PositionMs);

        // A second along the timeline, not the recording: from just before the cut, past it into what plays next.
        editor.SeekTo(900);
        editor.JumpForwardCommand.Execute(null);
        Assert.Equal(2_900, editor.PositionMs);
        editor.JumpBackCommand.Execute(null);
        Assert.Equal(900, editor.PositionMs);
        editor.JumpBackCommand.Execute(null);
        Assert.Equal(0, editor.PositionMs);
    });

    [Fact]
    public Task Dismiss_ClearsTheMarksFirstThenAsksToCloseAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        var closeRequests = 0;
        editor.CloseRequested += (_, _) => closeRequests++;
        Mark(editor, 1_000, 2_000);

        editor.DismissCommand.Execute(null);
        Assert.Null(editor.InMs);
        Assert.Equal(0, closeRequests);

        editor.DismissCommand.Execute(null);
        Assert.Equal(1, closeRequests);
    });

    [Fact]
    public Task Zoom_ButtonsZoomAboutThePlayheadAndFitShowsItAllAgainAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        var timeline = editor.Timeline;
        Assert.Equal(DURATION_MS, timeline.Viewport.LengthMs);
        Assert.True(timeline.ZoomInCommand.CanExecute(null));
        Assert.False(timeline.ZoomOutCommand.CanExecute(null));
        Assert.False(timeline.ZoomToFitCommand.CanExecute(null));

        editor.SeekTo(1_500);
        timeline.ZoomInCommand.Execute(null);

        Assert.Equal(DURATION_MS / 2, timeline.Viewport.LengthMs);
        Assert.Equal(750, timeline.Viewport.StartMs);
        Assert.True(timeline.ZoomOutCommand.CanExecute(null));

        timeline.ZoomToFitCommand.Execute(null);
        Assert.False(timeline.Viewport.IsZoomed);
        Assert.False(timeline.ZoomToFitCommand.CanExecute(null));
    });

    [Fact]
    public Task Zoomed_PlayingKeepsThePlayheadInSightToTheEndAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        var viewport = editor.Timeline.Viewport;
        editor.Timeline.ZoomInCommand.Execute(null);
        editor.Timeline.ZoomInCommand.Execute(null);
        Assert.Equal(0, viewport.StartMs);

        var outOfSight = 0;
        void Watch(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(VideoEditorViewModel.PositionMs)
                && (editor.PlayheadResultMs < viewport.StartMs || editor.PlayheadResultMs > viewport.EndMs))
            {
                outOfSight++;
            }
        }

        editor.PropertyChanged += Watch;
        await PlayToTheEndAsync(editor, service);
        editor.PropertyChanged -= Watch;

        Assert.Equal(0, outOfSight);
        Assert.Equal(DURATION_MS, viewport.EndMs);
    });

    [Fact]
    public Task Zoomed_StepsAndEndBringThePlayheadBackIntoSightAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        var viewport = editor.Timeline.Viewport;
        editor.Timeline.ZoomInCommand.Execute(null);
        editor.Timeline.ZoomInCommand.Execute(null);

        editor.SeekTo(DURATION_MS);
        Assert.Equal(DURATION_MS, viewport.EndMs);

        editor.SeekTo(0);
        Assert.Equal(0, viewport.StartMs);
    });

    [Fact]
    public Task Zoomed_JoinAtThePlayhead_ReachesAsFarAsTheTimelinesZoomAsync() => RunAsync(async (editor, service) =>
    {
        // A split alone is no change to carry on with: a cut makes the edit one.
        service.KeptEdit = EditDecisionList.Whole(DURATION_MS).Cut(2_000, DURATION_MS).Split(1_000);
        await LoadAsync(editor);
        editor.SeekTo(1_007);
        Assert.True(editor.JoinAtPlayheadCommand.CanExecute(null));

        editor.Timeline.ZoomLevel = 1;
        editor.SeekTo(1_007);

        Assert.False(editor.JoinAtPlayheadCommand.CanExecute(null));
    });

    [Fact]
    public Task Preview_IsBoundedByTwiceTheRecordingsOwnSizeAsync() => RunAsync(async (editor, _) =>
    {
        Assert.Equal(double.PositiveInfinity, editor.PreviewMaxWidth);

        await LoadAsync(editor);

        Assert.Equal(EDGE * VideoEditorViewModel.PREVIEW_UPSCALE_LIMIT, editor.PreviewMaxWidth);
        Assert.Equal(EDGE * VideoEditorViewModel.PREVIEW_UPSCALE_LIMIT, editor.PreviewMaxHeight);
    });

    [Fact]
    public Task Speed_StepsThroughHalfToDoubleAndStopsAtEitherEndAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.Equal(1, editor.SelectedSpeed.Value);
        Assert.Equal([0.5, 0.75, 1, 1.25, 1.5, 2], editor.SpeedOptions.Select(option => option.Value));

        for (var press = 0; press < 10; press++)
        {
            editor.FasterCommand.Execute(null);
        }

        Assert.Equal(2, editor.SelectedSpeed.Value);
        Assert.False(editor.FasterCommand.CanExecute(null));

        editor.SlowerCommand.Execute(null);
        Assert.Equal(1.5, editor.SelectedSpeed.Value);
        Assert.True(editor.FasterCommand.CanExecute(null));

        // A combo box clearing its selection leaves the normal speed, not none.
        editor.SelectedSpeed = null!;
        Assert.Equal(1, editor.SelectedSpeed.Value);
    });

    [Fact]
    public Task Speed_Double_PlaysTwiceAsFarInTheSameTimeAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        editor.SelectedSpeed = editor.SpeedOptions[^1];

        editor.TogglePlayCommand.Execute(null);
        service.Time.Advance(TimeSpan.FromMilliseconds(500));
        await TestWait.UntilAsync(() => editor.PositionMs > 0, "a playback tick");

        Assert.Equal(1_000, editor.PositionMs, 0);

        // Changed while playing, it applies from now: half speed for the next 500 ms adds 250 ms.
        editor.SelectedSpeed = editor.SpeedOptions[0];
        service.Time.Advance(TimeSpan.FromMilliseconds(500));
        await TestWait.UntilAsync(() => editor.PositionMs > 1_000, "a playback tick");
        Assert.Equal(1_250, editor.PositionMs, 0);
        editor.TogglePlayCommand.Execute(null);
    });

    [Fact]
    public Task Shuttle_LPlaysThenSpeedsUp_KPauses_JSlowsDownThenGoesBackAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.SeekTo(2_000);

        editor.ShuttleForwardCommand.Execute(null);
        Assert.True(editor.IsPlaying);
        Assert.Equal(1, editor.SelectedSpeed.Value);

        editor.ShuttleForwardCommand.Execute(null);
        editor.ShuttleForwardCommand.Execute(null);
        Assert.Equal(1.5, editor.SelectedSpeed.Value);

        // Playing fast, J undoes an L; at normal speed it stops and goes back a second.
        editor.ShuttleBackCommand.Execute(null);
        Assert.Equal(1.25, editor.SelectedSpeed.Value);
        Assert.True(editor.IsPlaying);
        editor.ShuttleBackCommand.Execute(null);
        editor.ShuttleBackCommand.Execute(null);
        Assert.False(editor.IsPlaying);
        Assert.Equal(1, editor.SelectedSpeed.Value);
        Assert.Equal(1_000, editor.PositionMs);

        editor.ShuttleBackCommand.Execute(null);
        editor.ShuttleBackCommand.Execute(null);
        Assert.Equal(0, editor.PositionMs);

        editor.ShuttleForwardCommand.Execute(null);
        Assert.True(editor.IsPlaying);
        editor.ShuttleStopCommand.Execute(null);
        Assert.False(editor.IsPlaying);
        editor.ShuttleStopCommand.Execute(null);
        Assert.False(editor.IsPlaying);
    });

    [Fact]
    public Task Shuttle_LCannotPlayWhatCannotBePlayedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);

            Assert.False(editor.ShuttleForwardCommand.CanExecute(null));
            Assert.True(editor.ShuttleBackCommand.CanExecute(null));
        },
        canPlay: false);

    [Fact]
    public Task Mute_ARecordingWithoutSound_IsOffAndSaysWhyAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        Assert.False(editor.CanMute);
        Assert.False(editor.ToggleMuteCommand.CanExecute(null));
        Assert.Contains("no sound", editor.MuteToolTip, StringComparison.Ordinal);
        Assert.Equal(editor.MuteToolTip, editor.VolumeToolTip);

        editor.ToggleMuteCommand.Execute(null);
        Assert.False(editor.IsMuted);
        Assert.Equal("Mute", editor.MuteName);
    });

    [Fact]
    public Task GoToStartAndEnd_MoveThePlayheadToEitherEndAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        editor.GoToEndCommand.Execute(null);
        Assert.Equal(DURATION_MS, editor.PositionMs);

        editor.GoToStartCommand.Execute(null);
        Assert.Equal(0, editor.PositionMs);
    });

    [Fact]
    public Task Filmstrip_IsOpenedWithTheRecordingAndWaitsWhilePlayingAsync() => RunAsync(async (editor, _) =>
    {
        Assert.Null(editor.Filmstrip);

        await LoadAsync(editor);
        var filmstrip = Assert.IsType<EditorFilmstrip>(editor.Filmstrip);
        Assert.False(filmstrip.IsPaused);

        editor.TogglePlayCommand.Execute(null);
        Assert.True(filmstrip.IsPaused);

        editor.TogglePlayCommand.Execute(null);
        Assert.False(filmstrip.IsPaused);
    });

    [Fact]
    public Task SaveToolTip_SaysWhatIsMissingUntilThereIsSomethingToSaveAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        var nothingYet = editor.SaveToolTip;
        Assert.Equal("0:03.0", editor.ResultText);

        Mark(editor, 1000, 1100);
        editor.TrimToSelectionCommand.Execute(null);
        Assert.Equal(EditDecisionList.TOO_SHORT_MESSAGE, editor.SaveToolTip);

        editor.UndoCommand.Execute(null);
        Mark(editor, 1000, 2000);
        editor.CutSelectionCommand.Execute(null);

        Assert.Equal("0:02.0", editor.ResultText);
        Assert.Contains("Ctrl+S", editor.SaveToolTip, StringComparison.Ordinal);
        Assert.DoesNotContain("Ctrl+S", nothingYet, StringComparison.Ordinal);
    });

    [Fact]
    public Task Volume_ReadsAsAPercentageOrMutedAsync() => RunAsync((editor, _) =>
    {
        Assert.Equal("100%", editor.VolumeText);

        editor.Volume = 0.42;
        Assert.Equal("42%", editor.VolumeText);

        editor.IsMuted = true;
        Assert.Equal("Muted", editor.VolumeText);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Split_MakesTwoPartsAsOneUndoStepWithNothingToSaveAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        editor.SeekTo(1_200);
        editor.SplitAtPlayheadCommand.Execute(null);

        Assert.Equal([new TimeRange(0, 1_200), new TimeRange(1_200, DURATION_MS)], editor.Segments);
        Assert.True(editor.CanUndo);
        Assert.False(editor.CanSave);
        Assert.False(editor.HasUnsavedEdits);
        Assert.Contains("Click a clip", editor.HintText, StringComparison.Ordinal);

        editor.SplitAtPlayheadCommand.Execute(null);
        editor.UndoCommand.Execute(null);
        Assert.Equal([new TimeRange(0, DURATION_MS)], editor.Segments);
        Assert.False(editor.CanUndo);
    });

    [Fact]
    public Task Split_InACut_SaysWhyAndAddsNoStepAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 1_000, 2_000);
        editor.CutSelectionCommand.Execute(null);

        editor.SeekTo(1_500);
        editor.SplitAtPlayheadCommand.Execute(null);
        editor.UndoCommand.Execute(null);

        Assert.True(editor.Edits!.IsUnchanged);
        Assert.False(editor.CanUndo);
    });

    [Fact]
    public Task ClickOnAPart_SelectsIt_AndDeleteRemovesItAsOneStepAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        editor.SeekTo(2_000);
        editor.SplitAtPlayheadCommand.Execute(null);

        editor.SelectPartAt(1_500);
        Assert.Equal((1_000L, 2_000L), (editor.InMs!.Value, editor.OutMs!.Value));

        editor.CutSelectionCommand.Execute(null);
        Assert.Equal([new TimeRange(0, 1_000), new TimeRange(2_000, DURATION_MS)], editor.KeptRanges);
        Assert.Equal("1 cut · 1.0 s removed", editor.CutsSummaryText);

        editor.UndoCommand.Execute(null);
        Assert.True(editor.Edits!.IsUnchanged);
        Assert.Equal(3, editor.Segments.Count);
    });

    [Fact]
    public Task ClickOnAPart_WithOnlyInMarked_LeavesTheMarkForOAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        editor.SeekTo(500);
        editor.MarkInCommand.Execute(null);

        editor.SelectPartAt(2_000);

        Assert.Equal(500, editor.InMs);
        Assert.Null(editor.OutMs);
    });

    [Fact]
    public Task ClickOnACut_DropsTheSelection_AndOneWholePartIsNotSelectedAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.SelectPartAt(1_500);
        Assert.False(editor.HasSelection);

        Mark(editor, 1_000, 2_000);
        editor.CutSelectionCommand.Execute(null);
        editor.SelectPartAt(2_500);
        Assert.Equal((2_000L, DURATION_MS), (editor.InMs!.Value, editor.OutMs!.Value));

        editor.SelectPartAt(1_500);
        Assert.False(editor.HasSelection);
    });

    [Fact]
    public Task Cuts_ListWhatWasRemoved_JumpToOne_AndRestoreItAsOneStepAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 0, 500);
        editor.CutSelectionCommand.Execute(null);
        Mark(editor, 1_000, 1_800);
        editor.CutSelectionCommand.Execute(null);

        Assert.Equal("1 cut, 1 trim · 1.3 s removed", editor.CutsSummaryText);
        Assert.Equal("1 cut, 1 trim", editor.CutsCountText);
        var cuts = editor.Cuts;
        Assert.Equal(["Trimmed from the start", "Cut 1"], cuts.Select(cut => cut.KindText));
        // Where each sits on the timeline: a cut part is at the cut it left.
        Assert.Equal("at 0:00.5", cuts[1].RangeText);
        Assert.Equal("0.8 s", cuts[1].LengthText);

        editor.JumpToCutCommand.Execute(cuts[1]);
        Assert.Equal(1_000, editor.PositionMs);
        Assert.True(editor.IsInCut);

        editor.RestoreCutCommand.Execute(cuts[1]);
        Assert.Equal([new TimeRange(500, DURATION_MS)], editor.KeptRanges);
        Assert.Single(editor.Cuts);

        editor.UndoCommand.Execute(null);
        Assert.Equal(2, editor.Cuts.Count);
    });

    [Fact]
    public Task Cuts_BetweenTheEndsAreNumberedInTimeOrderAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 2_000, 2_400);
        editor.CutSelectionCommand.Execute(null);
        Mark(editor, 600, 900);
        editor.CutSelectionCommand.Execute(null);
        Mark(editor, 2_800, DURATION_MS);
        editor.CutSelectionCommand.Execute(null);

        Assert.Equal(["Cut 1", "Cut 2", "Trimmed from the end"], editor.Cuts.Select(cut => cut.KindText));
        Assert.Equal(600, editor.Cuts[0].StartMs);
    });

    [Fact]
    public Task JoinAt_RemovesTheSplitAsOneUndoStepAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        editor.SeekTo(2_000);
        editor.SplitAtPlayheadCommand.Execute(null);

        editor.JoinAt(1_000);
        Assert.Equal([new TimeRange(0, 2_000), new TimeRange(2_000, DURATION_MS)], editor.Segments);

        editor.JoinAt(1_500);
        editor.UndoCommand.Execute(null);
        Assert.Equal(3, editor.Segments.Count);
    });

    [Fact]
    public Task Menu_OnASplit_OffersJoin_AndSplitHereSplitsWhereClickedAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.OpenMenuAt(1_200, reachMs: 20);
        Assert.False(editor.MenuOnSplit);
        Assert.False(editor.DeleteHereCommand.CanExecute(null));
        editor.SplitHereCommand.Execute(null);
        Assert.Equal([1_200L], editor.Edits!.SplitPoints);
        Assert.Equal(0, editor.PositionMs);

        editor.OpenMenuAt(1_210, reachMs: 20);
        Assert.True(editor.MenuOnSplit);
        editor.JoinHereCommand.Execute(null);
        Assert.Empty(editor.Edits!.SplitPoints);
    });

    [Fact]
    public Task Menu_DeleteAndKeep_ActOnThePartOrTheSelectionClickedAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);

        editor.OpenMenuAt(500, reachMs: 0);
        Assert.Equal("Delete this part", editor.DeleteHereText);
        editor.DeleteHereCommand.Execute(null);
        Assert.Equal([new TimeRange(1_000, DURATION_MS)], editor.KeptRanges);

        Mark(editor, 1_500, 2_500);
        editor.OpenMenuAt(2_000, reachMs: 0);
        Assert.Equal("Keep only the selection", editor.KeepHereText);
        editor.KeepHereCommand.Execute(null);
        Assert.Equal([new TimeRange(1_500, 2_500)], editor.KeptRanges);
        Assert.False(editor.HasSelection);
    });

    [Fact]
    public Task Menu_OnACut_RestoresIt_AndMarksMoveThePlayheadAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 1_000, 2_000);
        editor.CutSelectionCommand.Execute(null);

        editor.OpenMenuAt(1_500, reachMs: 0);
        Assert.True(editor.MenuOnCut);
        Assert.False(editor.SplitHereCommand.CanExecute(null));
        editor.RestoreHereCommand.Execute(null);
        Assert.True(editor.Edits!.IsUnchanged);

        editor.OpenMenuAt(700, reachMs: 0);
        Assert.False(editor.MenuOnCut);
        editor.MarkInHereCommand.Execute(null);
        editor.OpenMenuAt(2_300, reachMs: 0);
        editor.MarkOutHereCommand.Execute(null);
        Assert.Equal((700L, 2_300L), (editor.InMs!.Value, editor.OutMs!.Value));
        Assert.Equal(2_300, editor.PositionMs);
    });

    [Fact]
    public Task ZoomToSelection_FillsTheLanesWithItAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.False(editor.ZoomToSelectionCommand.CanExecute(null));

        Mark(editor, 1_000, 2_000);
        editor.ZoomToSelectionCommand.Execute(null);

        Assert.True(editor.Timeline.Viewport.IsZoomed);
        Assert.Equal(900, editor.Timeline.Viewport.StartMs, 0);
        Assert.Equal(2_100, editor.Timeline.Viewport.EndMs, 0);
    });

    [Fact]
    public Task Clock_ReadsTheTimeline_AndTheRecordingTimeShowsOnceCut_SayingWhenOnACutAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.False(editor.ShowRecordingPosition);
        Assert.Equal("0:03.0", editor.DurationText);

        Mark(editor, 500, 1_500);
        editor.CutSelectionCommand.Execute(null);
        editor.SeekTo(2_000);
        Assert.True(editor.ShowRecordingPosition);
        Assert.Equal(("0:01.0", "0:02.0"), (editor.PositionText, editor.DurationText));
        Assert.Equal("0:02.0 in recording", editor.RecordingPositionText);

        editor.SeekTo(1_000);
        Assert.Equal("Not in result", editor.RecordingPositionText);
    });

    [Fact]
    public Task StillPictures_AreFetchedOffTheUiThreadAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        var shown = editor.Preview;

        editor.SeekTo(1_700);
        await TestWait.UntilAsync(() => !ReferenceEquals(shown, editor.Preview), "the new picture");

        Assert.False(service.Frames.FetchedOnUiThread);
    });

    [Fact]
    public Task PlayToolTip_BeforeOpening_DoesNotBlameMp4sAsync() => RunAsync((editor, _) =>
    {
        Assert.False(editor.CanPlay);
        Assert.DoesNotContain("MP4", editor.PlayToolTip, StringComparison.Ordinal);
        return Task.CompletedTask;
    });

    [Fact]
    public Task Changes_ListWhatIsInEffectNow_InTimelineOrder_WithPlainWordsAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.Empty(editor.Changes);
        Assert.False(editor.HasAnyChanges);
        Assert.Equal(string.Empty, editor.ChangesCountText);

        MakeOneOfEachChange(editor);

        Assert.Equal(
            [
                (EditorChangeKind.TrimmedStart, "Trimmed start"),
                (EditorChangeKind.Cut, "Cut 1"),
                (EditorChangeKind.Split, "Split"),
                (EditorChangeKind.Muted, "Muted"),
                (EditorChangeKind.TrimmedEnd, "Trimmed end"),
            ],
            editor.Changes.Select(change => (change.Kind, change.Title)));
        // Times as the timeline's ruler reads them, so each row matches what is seen there.
        Assert.StartsWith("at 0:00.0 · ", editor.Changes[0].Detail, StringComparison.Ordinal);
        Assert.StartsWith("at 0:00.5 · ", editor.Changes[1].Detail, StringComparison.Ordinal);
        Assert.Equal("at 0:00.8", editor.Changes[2].Detail);
        Assert.StartsWith("0:01.3 – 0:01.7 · ", editor.Changes[3].Detail, StringComparison.Ordinal);
        Assert.Equal("5 changes", editor.ChangesCountText);
        Assert.True(editor.HasAnyChanges);
    });

    [Fact]
    public Task Changes_RemoveAnyOne_InAnyOrder_TakesBackOnlyThat_AndLeavesNoTraceAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        MakeOneOfEachChange(editor);

        // Muted first, then the trimmed start, the split, the cut and the trimmed end: not the order they were made in.
        foreach (var kind in new[] { EditorChangeKind.Muted, EditorChangeKind.TrimmedStart, EditorChangeKind.Split, EditorChangeKind.Cut })
        {
            var before = editor.Changes.Where(change => change.Kind != kind).Select(change => change.Title).ToList();
            editor.RemoveChangeCommand.Execute(editor.Changes.Single(change => change.Kind == kind));
            Assert.Equal(before, editor.Changes.Select(change => change.Title));
            Assert.DoesNotContain(editor.Changes, change => change.Title.Contains("Remov", StringComparison.Ordinal));
        }

        Assert.Empty(editor.Edits!.Muted);
        Assert.Empty(editor.Edits.SplitPoints);
        Assert.Equal([new TimeRange(0, 2_800)], editor.KeptRanges);

        editor.RemoveChangeCommand.Execute(editor.Changes.Single());
        Assert.Empty(editor.Changes);
        Assert.True(editor.Edits!.IsUnchanged);
        Assert.Equal(string.Empty, editor.ChangesCountText);
    });

    [Fact]
    public Task Changes_UndoAfterARemove_BringsItBack_AndRedoTakesItAgainAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 1_000, 2_000);
        editor.CutSelectionCommand.Execute(null);
        var cut = Assert.Single(editor.Changes);

        editor.RemoveChangeCommand.Execute(cut);
        Assert.Empty(editor.Changes);
        Assert.Equal("Undo “Remove Cut 1” (Ctrl+Z)", editor.UndoToolTip);

        editor.UndoCommand.Execute(null);
        Assert.Equal([cut], editor.Changes);
        editor.RedoCommand.Execute(null);
        Assert.Empty(editor.Changes);
    });

    [Fact]
    public Task Changes_ClickOne_MovesThePlayheadThere_AndBringsItIntoViewAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 2_000, 2_500);
        editor.CutSelectionCommand.Execute(null);
        editor.SeekTo(0);
        editor.Timeline.Viewport.ShowRange(0, 500);
        Assert.True(editor.Timeline.Viewport.IsZoomed);

        editor.JumpToChangeCommand.Execute(editor.Changes.Single());

        Assert.Equal(2_000, editor.PositionMs);
        Assert.True(editor.Timeline.Viewport.StartMs <= 2_000 && editor.Timeline.Viewport.EndMs >= 2_000);
        Assert.Single(editor.Changes);
    });

    [Fact]
    public Task Changes_UndoAndRedo_SayWhatTheyWouldDo_ButNoStepIsListedAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.Equal("Nothing to undo yet", editor.UndoToolTip);
        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        Assert.Equal("Undo “Split at 0:01.0” (Ctrl+Z)", editor.UndoToolTip);

        editor.UndoCommand.Execute(null);
        Assert.Empty(editor.Changes);
        Assert.Equal("Redo “Split at 0:01.0” (Ctrl+Y)", editor.RedoToolTip);

        editor.RedoCommand.Execute(null);
        Assert.Equal("Split", Assert.Single(editor.Changes).Title);
        Assert.Equal("Nothing to redo", editor.RedoToolTip);
    });

    [Fact]
    public Task Changes_WhileSaving_CannotBeRemovedAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Mark(editor, 500, 1_000);
        editor.CutSelectionCommand.Execute(null);
        service.HoldSave = new TaskCompletionSource();
        var saving = editor.SaveCommand.ExecuteAsync(null);
        await TestWait.UntilAsync(() => editor.IsSaving);

        var cut = editor.Changes.Single();
        Assert.False(editor.RemoveChangeCommand.CanExecute(cut));
        Assert.False(editor.RemoveAllChangesCommand.CanExecute(null));
        editor.RemoveChangeCommand.Execute(cut);

        Assert.Single(editor.Changes);
        service.HoldSave.SetResult();
        await saving;
    });

    [Fact]
    public Task RemoveAllChanges_AsksFirst_ThenGoesBackToTheOriginal_AndUndoBringsThemBackAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Assert.False(editor.RemoveAllChangesCommand.CanExecute(null));
        Assert.Equal("There are no changes to remove", editor.RemoveAllChangesToolTip);
        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        Mark(editor, 2_000, 2_500);
        editor.CutSelectionCommand.Execute(null);
        Assert.True(editor.RemoveAllChangesCommand.CanExecute(null));

        await editor.RemoveAllChangesCommand.ExecuteAsync(null);
        Assert.Single(service.Dialogs.Confirms);
        Assert.Equal(2, editor.Changes.Count);

        service.Dialogs.ConfirmAnswer = true;
        await editor.RemoveAllChangesCommand.ExecuteAsync(null);
        Assert.Empty(editor.Changes);
        Assert.True(editor.Edits!.IsUnchanged);
        Assert.Single(editor.Segments);
        Assert.False(editor.RemoveAllChangesCommand.CanExecute(null));
        Assert.Equal("Undo “Remove all changes” (Ctrl+Z)", editor.UndoToolTip);

        editor.UndoCommand.Execute(null);
        Assert.Equal(2, editor.Changes.Count);
        Assert.Equal(3, editor.Segments.Count);
    });

    [Fact]
    public Task Guide_ShowsWhenOpened_GoesAtTheFirstChange_AndTheHelpButtonBringsItBackAsync() => RunAsync(async (editor, _) =>
    {
        Assert.False(editor.ShowGuide);
        await LoadAsync(editor);
        Assert.True(editor.ShowGuide);

        editor.SeekTo(1_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        Assert.False(editor.ShowGuide);
        editor.UndoCommand.Execute(null);
        Assert.False(editor.ShowGuide);

        editor.ToggleGuideCommand.Execute(null);
        Assert.True(editor.ShowGuide);
        editor.ToggleGuideCommand.Execute(null);
        Assert.False(editor.ShowGuide);

        editor.ToggleGuideCommand.Execute(null);
        editor.RedoCommand.Execute(null);
        Assert.True(editor.ShowGuide);
        editor.SeekTo(2_000);
        editor.SplitAtPlayheadCommand.Execute(null);
        Assert.False(editor.ShowGuide);
    });

    [Fact]
    public Task Guide_GotIt_HidesItBeforeAnyChangeAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        editor.DismissGuideCommand.Execute(null);

        Assert.False(editor.ShowGuide);
        Assert.False(editor.CanUndo);
    });

    [Fact]
    public Task Export_OpensOnceOpen_ClosesOnEscape_AndWhenTheSaveStartsAsync() => RunAsync(async (editor, _) =>
    {
        Assert.False(editor.OpenExportCommand.CanExecute(null));
        await LoadAsync(editor);
        editor.OpenExportCommand.Execute(null);
        Assert.True(editor.IsExportOpen);
        editor.DismissCommand.Execute(null);
        Assert.False(editor.IsExportOpen);

        editor.OpenExportCommand.Execute(null);
        editor.IsSaving = true;
        Assert.False(editor.IsExportOpen);
        editor.IsSaving = false;

        // The pill of removed parts opens Changes in the media panel; on a narrow window as a flyout, which Esc closes.
        editor.IsNarrowLayout = true;
        editor.ShowChangesCommand.Execute(null);
        Assert.Equal((MediaTab.Changes, true), (editor.Media.SelectedTab, editor.Media.IsFlyoutOpen));
        editor.DismissCommand.Execute(null);
        Assert.False(editor.Media.IsFlyoutOpen);
    });

    [Fact]
    public Task Toolbar_SplitJoinAndRestore_WorkOnWhatIsAtThePlayhead_AndSayWhyWhenOffAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.False(editor.JoinAtPlayheadCommand.CanExecute(null));
        Assert.Contains("Nothing to join", editor.JoinToolTip, StringComparison.Ordinal);
        Assert.False(editor.RestoreAtPlayheadCommand.CanExecute(null));
        Assert.Contains("Nothing to bring back", editor.RestoreToolTip, StringComparison.Ordinal);
        Assert.False(editor.SplitAtPlayheadCommand.CanExecute(null));

        // Split at the playhead, and Join is offered right there; Split is not, as it is already split.
        editor.SeekTo(1_000);
        Assert.True(editor.SplitAtPlayheadCommand.CanExecute(null));
        editor.SplitAtPlayheadCommand.Execute(null);
        Assert.False(editor.SplitAtPlayheadCommand.CanExecute(null));
        Assert.True(editor.JoinAtPlayheadCommand.CanExecute(null));
        Assert.Equal("Join the two parts at 0:01.0 back into one", editor.JoinToolTip);

        // Away from the split, selecting a part beside it is what offers Join.
        editor.SeekTo(2_500);
        Assert.False(editor.JoinAtPlayheadCommand.CanExecute(null));
        editor.SelectPartAt(500);
        Assert.True(editor.JoinAtPlayheadCommand.CanExecute(null));
        editor.JoinAtPlayheadCommand.Execute(null);
        Assert.Single(editor.Segments);
        Assert.Equal("Undo “Join parts at 0:01.0” (Ctrl+Z)", editor.UndoToolTip);

        // On a removed part, Restore brings it back and Split says why it is off.
        Mark(editor, 1_000, 2_000);
        editor.CutSelectionCommand.Execute(null);
        editor.SeekTo(1_500);
        Assert.False(editor.SplitAtPlayheadCommand.CanExecute(null));
        Assert.Contains("removed part", editor.SplitToolTip, StringComparison.Ordinal);
        Assert.Equal("Bring back Cut 1 (at 0:01.0)", editor.RestoreToolTip);
        editor.RestoreAtPlayheadCommand.Execute(null);
        Assert.True(editor.Edits!.IsUnchanged);
        Assert.Equal("Undo “Bring back Cut 1” (Ctrl+Z)", editor.UndoToolTip);
    });

    [Fact]
    public Task Undo_PastItsLimit_DropsTheOldestSteps_ButCanStillGoBackToTheOpenedRecordingAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        for (var ms = 1; ms <= VideoEditorViewModel.MAX_HISTORY + 10; ms++)
        {
            editor.SeekTo(ms * 5);
            editor.SplitAtPlayheadCommand.Execute(null);
        }

        var undone = 0;
        while (editor.CanUndo)
        {
            editor.UndoCommand.Execute(null);
            undone++;
        }

        Assert.Equal(VideoEditorViewModel.MAX_HISTORY - 1, undone);
        Assert.Single(editor.Segments);
        Assert.Empty(editor.Changes);
    });

    [Fact]
    public Task MutePart_SilencesTheSelection_ShowsAsAChange_AndPressingAgainTurnsItBackOnAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));
        Assert.False(editor.MutePartCommand.CanExecute(null));
        Assert.StartsWith("Select a part first", editor.MutePartToolTip, StringComparison.Ordinal);

        Mark(editor, 1_000, 1_500);
        Assert.Equal(VideoEditorViewModel.MUTE_PART_TEXT, editor.MutePartText);
        editor.MutePartCommand.Execute(null);

        Assert.Equal([new TimeRange(1_000, 1_500)], editor.MutedRanges);
        Assert.Equal([new TimeRange(0, DURATION_MS)], editor.KeptRanges);
        Assert.Equal(EditorChangeKind.Muted, Assert.Single(editor.Changes).Kind);
        Assert.Equal(VideoEditorViewModel.UNMUTE_PART_TEXT, editor.MutePartText);
        Assert.True(editor.CanSave);

        editor.MutePartCommand.Execute(null);
        Assert.Empty(editor.MutedRanges);
        Assert.Empty(editor.Changes);

        editor.UndoCommand.Execute(null);
        Assert.Equal([new TimeRange(1_000, 1_500)], editor.MutedRanges);

        // With nothing selected, the playhead on a muted stretch is enough to turn it back on.
        editor.ClearMarksCommand.Execute(null);
        editor.SeekTo(1_200);
        Assert.Equal(VideoEditorViewModel.UNMUTE_PART_TEXT, editor.MutePartText);
        editor.MutePartCommand.Execute(null);
        Assert.Empty(editor.MutedRanges);
    });

    [Fact]
    public Task MutePart_RecordingWithoutSound_IsOff_AndSaysWhyAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 1_000, 1_500);

        Assert.False(editor.MutePartCommand.CanExecute(null));
        Assert.Equal("This recording has no sound to edit", editor.MutePartToolTip);
        Assert.False(editor.FindQuietPartsCommand.CanExecute(null));
        Assert.Equal("This recording has no sound to edit", editor.FindQuietToolTip);
    });

    [Fact]
    public Task QuietParts_FoundFromTheWaveform_FollowTheSettings_AndRemoveAllIsOneStepAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween(new TimeRange(600, 1_700), new TimeRange(2_000, DURATION_MS))));
        Assert.True(editor.FindQuietPartsCommand.CanExecute(null));
        Assert.Empty(editor.QuietParts);

        editor.FindQuietPartsCommand.Execute(null);

        // Each is pulled in a little from the sound around it, but not from the end of the recording.
        Assert.Equal([new TimeRange(750, 1_550), new TimeRange(2_150, DURATION_MS)], editor.QuietRanges);
        Assert.StartsWith("Found 2 quiet parts · ", editor.QuietSummaryText, StringComparison.Ordinal);
        Assert.Equal("Remove all 2 quiet parts", editor.RemoveAllQuietText);

        editor.SelectedQuietLength = editor.QuietLengths.Single(length => length.Ms == 2_000);
        Assert.Empty(editor.QuietParts);
        Assert.StartsWith("No quiet parts longer than 2 seconds", editor.QuietSummaryText, StringComparison.Ordinal);
        editor.SelectedQuietLength = editor.QuietLengths.Single(length => length.Ms == 1_000);

        editor.RemoveAllQuietPartsCommand.Execute(null);

        Assert.Equal([new TimeRange(0, 750), new TimeRange(1_550, 2_150)], editor.KeptRanges);
        Assert.Equal([EditorChangeKind.Cut, EditorChangeKind.TrimmedEnd], editor.Changes.Select(change => change.Kind));
        Assert.Empty(editor.QuietParts);
        Assert.Equal("Undo “Removed 2 quiet parts (1.7 s)” (Ctrl+Z)", editor.UndoToolTip);

        editor.UndoCommand.Execute(null);
        Assert.True(editor.Edits!.IsUnchanged);
        Assert.Equal(2, editor.QuietParts.Count);
    });

    [Fact]
    public Task QuietParts_RemoveOne_LeavesTheOthers_AndHideTakesTheMarksAwayAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween(new TimeRange(600, 1_700), new TimeRange(2_000, DURATION_MS))));
        editor.FindQuietPartsCommand.Execute(null);

        editor.JumpToQuietPartCommand.Execute(editor.QuietParts[1]);
        Assert.Equal(2_150, editor.PositionMs);
        editor.RemoveQuietPartCommand.Execute(editor.QuietParts[0]);

        Assert.Equal([new TimeRange(2_150, DURATION_MS)], editor.QuietRanges);
        Assert.Equal("Remove the quiet part", editor.RemoveAllQuietText);
        Assert.Equal(EditorChangeKind.Cut, Assert.Single(editor.Changes).Kind);

        editor.HideQuietPartsCommand.Execute(null);
        Assert.Empty(editor.QuietRanges);
        Assert.False(editor.RemoveAllQuietPartsCommand.CanExecute(null));
    });

    [Fact]
    public Task SaveOptions_Recording_OffersNothingToChoose_AndSavesAsAlwaysAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Assert.False(editor.IsVideoSource);
        Assert.True(editor.ShowRecordingSaveNote);
        Assert.False(editor.ShowSizeChoices);
        Assert.False(editor.ShowWithoutSound);

        editor.SelectedQuality = editor.QualityChoices[0];
        Assert.Equal(VideoSaveOptions.Default, editor.SaveOptions);
        Assert.False(editor.CanSave);

        Mark(editor, 500, 1_000);
        editor.CutSelectionCommand.Execute(null);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal([VideoSaveOptions.Default], service.SavedOptions);
    });

    [Fact]
    public Task SaveOptions_Video_ChoicesGoToTheSave_AndChangeTheEstimateAsync() => RunAsync(
        async (editor, service) =>
        {
            await LoadAsync(editor);
            Assert.True(editor.IsVideoSource);
            Assert.False(editor.CanSave);
            Assert.False(editor.HasCustomSaveOptions);
            var balanced = editor.EstimatedSizeText;
            Assert.StartsWith("Estimated size: about ", balanced, StringComparison.Ordinal);

            editor.SelectedQuality = editor.QualityChoices.Single(choice => choice.Value == SaveQuality.Smaller);

            Assert.NotEqual(balanced, editor.EstimatedSizeText);
            Assert.True(editor.HasCustomSaveOptions);
            Assert.Equal("Saving as: Smaller file quality", editor.SaveOptionsToolTip);

            // A different quality alone is worth saving: the video is encoded again.
            Assert.True(editor.CanSave);
            await editor.SaveCommand.ExecuteAsync(null);
            Assert.Equal([new VideoSaveOptions(SaveQuality.Smaller)], service.SavedOptions);
        },
        mp4: true);

    [Fact]
    public Task SaveOptions_Video_WithoutSound_OnlyCountsWhenThereIsSoundAsync() => RunAsync(
        async (editor, service) =>
        {
            await LoadAsync(editor);
            editor.WithoutSound = true;
            Assert.False(editor.ShowWithoutSound);
            Assert.Equal(VideoSaveOptions.Default, editor.SaveOptions);

            editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));
            Assert.True(editor.ShowWithoutSound);
            Assert.Equal(new VideoSaveOptions(WithoutSound: true), editor.SaveOptions);
            Assert.Equal("Saving as: without sound", editor.SaveOptionsToolTip);

            await editor.SaveCommand.ExecuteAsync(null);
            Assert.True(Assert.Single(service.SavedOptions).WithoutSound);
        },
        mp4: true);

    [Fact]
    public Task SaveFrame_AddsAPictureBesideTheRecording_AndSaysSoForAMomentAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Assert.True(editor.SaveFrameCommand.CanExecute(null));
        editor.SeekTo(1_000);

        await editor.SaveFrameCommand.ExecuteAsync(null);

        var (name, png) = Assert.Single(service.SavedFrames);
        Assert.Equal("Recording 1 – frame at 0:01.0", name);
        Assert.Equal(ProbedImageFormat.Png, ImageProbe.Probe(png).Format);
        Assert.Equal(AttachmentKind.Image, Assert.Single(service.Added).Kind);
        Assert.Equal("Saved this frame as “Recording 1 – frame at 0:01.0” beside the recording.", editor.ToastText);
        Assert.True(editor.HasToast);

        service.Time.Advance(VideoEditorViewModel.ToastDuration);
        await TestWait.UntilAsync(() => !editor.HasToast, "the toast to go");
    });

    [Fact]
    public Task SaveFrame_Failure_SaysWhy_WithNoToastAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        service.FrameFailure = "The picture could not be saved: disk full";

        await editor.SaveFrameCommand.ExecuteAsync(null);

        Assert.Equal("The picture could not be saved: disk full", editor.ErrorText);
        Assert.False(editor.HasToast);
        Assert.Empty(service.Added);
        Assert.True(editor.SaveFrameCommand.CanExecute(null));
    });

    [Theory]
    [InlineData("meeting.mp4", 12_300, "meeting – frame at 0:12.3")]
    [InlineData("Recording 2.nxrec", 0, "Recording 2 – frame at 0:00.0")]
    [InlineData("Demo", 61_000, "Demo – frame at 1:01.0")]
    public void FrameName_NamesTheRecordingAndTheMoment(string source, long positionMs, string expected) =>
        Assert.Equal(expected, VideoEditorViewModel.FrameName(source, positionMs));

    [Fact]
    public Task SpeedUp_TheSelection_ShortensTheResult_IsOneChange_UndoableAndRemovableAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.False(editor.SpeedUpSelectionCommand.CanExecute(4d));
        Assert.StartsWith("Select a part of the timeline first", editor.SpeedUpToolTip, StringComparison.Ordinal);

        Mark(editor, 1_000, 3_000);
        Assert.True(editor.SpeedUpSelectionCommand.CanExecute(4d));
        Assert.False(editor.SpeedUpSelectionCommand.CanExecute(3d));
        editor.SpeedUpSelectionCommand.Execute(4d);

        Assert.Equal([new SpeedRange(new TimeRange(1_000, 3_000), 4)], editor.SpedUpRanges);
        Assert.Equal(1_500, editor.Edits!.ResultDurationMs);
        Assert.True(editor.SelectionIsSpedUp);
        var change = Assert.Single(editor.Changes);
        Assert.Equal((EditorChangeKind.SpedUp, "Sped up 4x"), (change.Kind, change.Title));
        Assert.EndsWith("now 0.5 s", change.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("silent", change.Detail, StringComparison.Ordinal);
        Assert.True(editor.CanSave);

        editor.UndoCommand.Execute(null);
        Assert.Empty(editor.SpedUpRanges);
        Assert.Equal(DURATION_MS, editor.Edits.ResultDurationMs);
        editor.RedoCommand.Execute(null);
        Assert.Single(editor.SpedUpRanges);

        editor.RemoveChangeCommand.Execute(editor.Changes[0]);
        Assert.Empty(editor.SpedUpRanges);
        Assert.Empty(editor.Changes);

        Mark(editor, 1_000, 2_000);
        editor.SpeedUpSelectionCommand.Execute(8d);
        Assert.EndsWith("silent", Assert.Single(editor.Changes).Detail, StringComparison.Ordinal);
        editor.NormalSpeedSelectionCommand.Execute(null);
        Assert.Empty(editor.SpedUpRanges);
        Assert.False(editor.NormalSpeedSelectionCommand.CanExecute(null));
    });

    [Fact]
    public Task SpeedUp_PlaysThatPartFaster_AndTheSaveCarriesItAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Mark(editor, 1_000, 3_000);
        editor.SpeedUpSelectionCommand.Execute(4d);
        editor.ClearMarksCommand.Execute(null);
        editor.SeekTo(0);
        List<double> seen = [];
        editor.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VideoEditorViewModel.PositionMs))
            {
                seen.Add(editor.PositionMs);
            }
        };
        await PlayToTheEndAsync(editor, service);

        // A tick a tenth of a second: 1 s at normal speed is ten ticks, then 2 s at four times is five, against 30 before.
        Assert.InRange(seen.Count, 14, 17);
        Assert.Contains(1_400, seen);

        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal([new SpeedRange(new TimeRange(1_000, 3_000), 4)], Assert.Single(service.Saves).Edits.SpedUp);
    });

    [Fact]
    public Task CleanUpSound_OnlyWithSound_AppliesWhenSaved_AndEachToggleIsAChangeAsync() => RunAsync(
        async (editor, service) =>
        {
            await LoadAsync(editor);
            Assert.False(editor.CanCleanUpSound);

            editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));
            Assert.True(editor.CanCleanUpSound);
            editor.ReduceNoise = true;
            editor.EvenVolume = true;
            Assert.True(editor.IsSoundCleanedUp);
            Assert.Equal([EditorChangeKind.NoiseReduced, EditorChangeKind.VolumeEvened], editor.Changes.Select(change => change.Kind));
            Assert.All(editor.Changes, change => Assert.Equal(VideoEditorViewModel.SOUND_FIX_DETAIL, change.Detail));

            editor.RemoveChangeCommand.Execute(editor.Changes[0]);
            Assert.False(editor.ReduceNoise);
            Assert.True(editor.EvenVolume);
            editor.UndoCommand.Execute(null);
            Assert.True(editor.ReduceNoise);

            await editor.SaveCommand.ExecuteAsync(null);
            Assert.Equal(new SoundCleanup(ReduceNoise: true, EvenVolume: true), Assert.Single(service.Saves).Edits.Sound);
        },
        mp4: true);

    [Fact]
    public Task CleanUpSound_RecordingWithoutSound_IsOffAndSaysWhyAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.False(editor.CanCleanUpSound);
        Assert.Equal("A screen recording without sound has nothing to clean up", editor.CleanUpSoundToolTip);
    });

    [Fact]
    public Task Arrow_DrawnByDragging_IsSelected_Recoloured_Moved_AndItsXRemovesOnlyItAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.StartArrowCommand.Execute(null);
        Assert.Equal(PictureEditMode.Arrow, editor.PictureMode);
        Assert.True(editor.IsDrawing);
        Assert.Equal(VideoEditorViewModel.ARROW_HINT, editor.HintText);
        Assert.False(editor.ShowPictureTools);

        editor.AddDrawn(new PictureRect(0.2, 0.2, 0.3, 0.3), ArrowTip.TopLeft);
        var mark = Assert.Single(editor.Marks);
        Assert.Equal((MarkShape.Arrow, ArrowTip.TopLeft, MarkColor.Red, MarkThickness.Medium), (mark.Shape, mark.Tip, mark.Color, mark.Thickness));
        Assert.Equal(new TimeRange(0, DURATION_MS), mark.Shown);
        Assert.Equal(PictureEditMode.None, editor.PictureMode);
        Assert.Equal(mark.Id, editor.SelectedLookId);
        Assert.True(editor.HasSelectedMark);
        Assert.False(editor.ShowPictureTools);
        Assert.Equal("Arrow", editor.SelectedMarkTitle);

        editor.SelectedMarkColorChoice = editor.MarkColorChoices.First(choice => choice.Value == MarkColor.Yellow);
        editor.SelectedMarkThicknessChoice = editor.MarkThicknessChoices.First(choice => choice.Value == MarkThickness.Thick);
        editor.MoveLook(mark.Id, new PictureRect(0.5, 0.5, 0.3, 0.3));
        var changed = Assert.Single(editor.Marks);
        Assert.Equal((MarkColor.Yellow, MarkThickness.Thick, new PictureRect(0.5, 0.5, 0.3, 0.3)), (changed.Color, changed.Thickness, changed.Area));

        editor.UndoCommand.Execute(null);
        Assert.Equal(new PictureRect(0.2, 0.2, 0.3, 0.3), Assert.Single(editor.Marks).Area);

        editor.DeselectLookCommand.Execute(null);
        Assert.True(editor.ShowPictureTools);
        editor.NewMarkColor = editor.MarkColorChoices.First(choice => choice.Value == MarkColor.Blue);
        editor.StartBoxCommand.Execute(null);
        editor.AddDrawn(new PictureRect(0.6, 0.1, 0.2, 0.2), ArrowTip.BottomRight);
        Assert.Equal([EditorChangeKind.Arrow, EditorChangeKind.Box], editor.Changes.Select(change => change.Kind).Order());
        Assert.Equal(MarkColor.Blue, editor.Marks.Single(item => item.Shape == MarkShape.Box).Color);

        editor.RemoveChangeCommand.Execute(editor.Changes.First(change => change.Kind == EditorChangeKind.Arrow));
        Assert.Equal(MarkShape.Box, Assert.Single(editor.Marks).Shape);
        editor.RemoveSelectedLookCommand.Execute(null);
        Assert.Empty(editor.Marks);
        Assert.Empty(editor.Changes);
    });

    [Fact]
    public Task Zoom_OverTheSelection_IsAChange_CannotOverlapAnother_AndIsSavedAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Mark(editor, 500, 2_000);
        editor.StartZoomCommand.Execute(null);
        Assert.True(editor.IsZooming);
        Assert.Equal(VideoEditorViewModel.ZOOM_HINT, editor.HintText);
        editor.AddDrawn(new PictureRect(0.5, 0.5, 0.25, 0.25), ArrowTip.BottomRight);

        var zoom = Assert.Single(editor.Zooms);
        Assert.Equal(new TimeRange(500, 2_000), zoom.Shown);
        Assert.True(editor.HasSelectedZoom);
        Assert.EndsWith("x closer", editor.SelectedZoomText, StringComparison.Ordinal);
        var change = Assert.Single(editor.Changes);
        Assert.Equal((EditorChangeKind.Zoom, VideoEditorViewModel.ZOOM_TITLE), (change.Kind, change.Title));

        editor.DeselectLookCommand.Execute(null);
        Mark(editor, 1_000, 2_500);
        editor.StartZoomCommand.Execute(null);
        editor.AddDrawn(new PictureRect(0.1, 0.1, 0.3, 0.3), ArrowTip.BottomRight);
        Assert.Single(editor.Zooms);
        Assert.Equal(PictureLooks.ZOOM_OVERLAP_MESSAGE, editor.ErrorText);
        editor.FinishPictureModeCommand.Execute(null);

        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal(zoom.Id, Assert.Single(Assert.Single(service.Saves).Edits.Looks.Zooms).Id);

        editor.SelectLook(zoom.Id);
        editor.RemoveSelectedLookCommand.Execute(null);
        Assert.Empty(editor.Zooms);
    });

    [Fact]
    public Task Zoom_MoveTheCamera_GlidesToTheSecondBox_AndHoldStillUndoesItAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 0, 3_000);
        editor.StartZoomCommand.Execute(null);
        editor.AddDrawn(new PictureRect(0, 0, 0.25, 0.25), ArrowTip.BottomRight);
        var zoom = Assert.Single(editor.Zooms);
        Assert.False(editor.SelectedZoomMoves);

        editor.ChooseZoomEndCommand.Execute(null);
        Assert.True(editor.IsChoosingZoomEnd);
        Assert.Equal(VideoEditorViewModel.ZOOM_END_HINT, editor.HintText);
        editor.AddDrawn(new PictureRect(0.75, 0.75, 0.25, 0.25), ArrowTip.BottomRight);

        var moving = Assert.Single(editor.Zooms);
        Assert.Equal(zoom.Id, moving.Id);
        Assert.True(moving.Moves);
        Assert.True(editor.SelectedZoomMoves);
        Assert.False(editor.IsChoosingZoomEnd);
        Assert.EndsWith("camera moves", Assert.Single(editor.Changes).Detail, StringComparison.Ordinal);

        // Mid-way the camera is between the two boxes; at the end of its glide it is on the second.
        var edits = editor.Edits!;
        var middle = edits.Looks.ZoomWindowAt(1_500, edits)!.Value;
        var late = edits.Looks.ZoomWindowAt(2_600, edits)!.Value;
        Assert.InRange(middle.X, 0.2, 0.55);
        Assert.InRange(late.X, 0.74, 0.76);

        editor.HoldZoomStillCommand.Execute(null);
        Assert.False(Assert.Single(editor.Zooms).Moves);
        editor.UndoCommand.Execute(null);
        Assert.True(Assert.Single(editor.Zooms).Moves);
    });

    /// <summary>A trim at each end, a cut, a muted stretch and a split: one of every change the panel lists.</summary>
    private static void MakeOneOfEachChange(VideoEditorViewModel editor)
    {
        editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));
        editor.TrimEnds(500, 2_800);
        Mark(editor, 1_000, 1_200);
        editor.CutSelectionCommand.Execute(null);
        Mark(editor, 2_000, 2_400);
        editor.MutePartCommand.Execute(null);
        editor.ClearMarksCommand.Execute(null);
        editor.SeekTo(1_500);
        editor.SplitAtPlayheadCommand.Execute(null);
    }

    [Fact]
    public Task HideArea_DrawnInHideMode_IsOneChange_MovableRestylable_AndItsXRemovesOnlyItAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.True(editor.ShowGuide);
        editor.StartHidingCommand.Execute(null);
        Assert.Equal(PictureEditMode.Hide, editor.PictureMode);
        Assert.False(editor.ShowGuide);

        editor.AddHiddenArea(new PictureRect(0.1, 0.1, 0.3, 0.3));
        var area = Assert.Single(editor.HiddenAreas);
        Assert.Equal(PictureEditMode.None, editor.PictureMode);
        Assert.Equal(area.Id, editor.SelectedLookId);
        Assert.Equal(new TimeRange(0, DURATION_MS), area.Shown);
        var change = Assert.Single(editor.Changes);
        Assert.Equal((EditorChangeKind.HiddenArea, "Hidden area"), (change.Kind, change.Title));

        editor.MoveHiddenArea(area.Id, new PictureRect(0.5, 0.5, 0.3, 0.3));
        editor.SetHideStyleCommand.Execute(HideStyle.Solid);
        Mark(editor, 1_000, 2_000);
        editor.ShowSelectedOverSelectionCommand.Execute(null);
        var moved = Assert.Single(editor.HiddenAreas);
        Assert.Equal((new PictureRect(0.5, 0.5, 0.3, 0.3), HideStyle.Solid, new TimeRange(1_000, 2_000)), (moved.Area, moved.Style, moved.Shown));
        Assert.Equal("Black box", editor.SelectedHideStyleChoice!.Label);

        editor.FadeIn = true;
        editor.RemoveChangeCommand.Execute(editor.Changes.Single(item => item.Kind == EditorChangeKind.HiddenArea));
        Assert.Empty(editor.HiddenAreas);
        Assert.Equal([EditorChangeKind.FadeIn], editor.Changes.Select(item => item.Kind));

        editor.UndoCommand.Execute(null);
        Assert.Equal(moved, Assert.Single(editor.HiddenAreas));
    });

    [Fact]
    public Task Crop_ShapeFitsTheFrame_PreviewShowsOnlyTheCrop_AndNoCropTakesItBackAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.StartCropCommand.Execute(null);
        Assert.True(editor.CropRect.IsWhole);

        editor.SelectedCropShape = editor.CropShapes.Single(shape => shape.Label == "16:9");
        Assert.Equal(16d / 9, editor.CropRect.Width / editor.CropRect.Height, 2);
        Assert.Equal(EditorChangeKind.Crop, Assert.Single(editor.Changes).Kind);

        editor.SetCrop(new PictureRect(0, 0, 0.5, 0.5));
        editor.FinishPictureModeCommand.Execute(null);
        await TestWait.UntilAsync(() => editor.Preview?.PixelSize.Width == EDGE / 2, "the cropped preview");
        Assert.Equal(EDGE / 2, editor.Preview!.PixelSize.Height);

        editor.RemoveCropCommand.Execute(null);
        Assert.False(editor.HasCrop);
        Assert.Empty(editor.Changes);
        await TestWait.UntilAsync(() => editor.Preview?.PixelSize.Width == EDGE, "the whole preview");
    });

    [Fact]
    public Task Text_TypedWords_ShowOnThePictureAsTheyAreTyped_AsOneUndoStep_AndUndoPutsTheBoxBackAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.NewCaptionText = "Hello";
        editor.AddCaptionCommand.Execute(null);
        Assert.False(editor.HasUnshownCaptionText);

        // Each keystroke is on the picture at once, as in CapCut; nothing waits for a button.
        foreach (var typed in new[] { "Hello ", "Hello t", "Hello th", "Hello there" })
        {
            editor.SelectedCaptionText = typed;
            Assert.Equal(typed.Trim(), Assert.Single(editor.Captions).Text);
            Assert.False(editor.HasUnshownCaptionText);
        }

        // The box keeps exactly what was typed, a trailing space included, while typing goes on.
        editor.SelectedCaptionText = "Hello there ";
        Assert.Equal("Hello there ", editor.SelectedCaptionText);

        // Blank words are not shown: the last ones stay on the picture, and the box is left blank to type in.
        editor.SelectedCaptionText = "   ";
        Assert.Equal("Hello there", Assert.Single(editor.Captions).Text);
        Assert.Equal("   ", editor.SelectedCaptionText);

        // The whole burst of typing is one step: undo puts the old words back on the picture and in the box.
        editor.SelectedCaptionText = "Hello there";
        editor.UndoCommand.Execute(null);
        Assert.Equal("Hello", Assert.Single(editor.Captions).Text);
        Assert.Equal("Hello", editor.SelectedCaptionText);
        Assert.False(editor.HasUnshownCaptionText);
        editor.RedoCommand.Execute(null);
        Assert.Equal("Hello there", editor.SelectedCaptionText);
    });

    [Fact]
    public Task Text_TypedWords_PutNoNoteOverThePicture_WhichWouldCoverThemAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.NewCaptionText = "Hello";
        editor.AddCaptionCommand.Execute(null);
        editor.DismissToastCommand.Execute(null);

        // The typed words are themselves on the picture; a "Type words" note there would sit over them.
        foreach (var typed in new[] { "Hello t", "Hello th", "Hello there" })
        {
            editor.SelectedCaptionText = typed;
            Assert.Equal(typed, Assert.Single(editor.Captions).Text);
            Assert.Equal(string.Empty, editor.ToastText);
        }

        // The step is still named where steps are named: undo says what it took back.
        editor.UndoCommand.Execute(null);
        Assert.Contains(VideoEditorViewModel.TYPE_TEXT_TITLE, editor.ToastText, StringComparison.Ordinal);
    });

    [Fact]
    public Task Text_AddedOverTheSelection_EditableInPlace_AndRemovedAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.False(editor.AddCaptionCommand.CanExecute(null));

        Mark(editor, 500, 1_500);
        editor.NewCaptionText = "  Hello   there ";
        Assert.Contains("0:00.5 – 0:01.5", editor.NewCaptionWhenText, StringComparison.Ordinal);
        editor.AddCaptionCommand.Execute(null);
        var caption = Assert.Single(editor.Captions);
        Assert.Equal(("Hello   there", CaptionPlacement.Bottom, CaptionSize.Medium, new TimeRange(500, 1_500)),
            (caption.Text, caption.Placement, caption.Size, caption.Shown));
        Assert.Equal(caption.Id, editor.SelectedLookId);
        Assert.Equal(string.Empty, editor.NewCaptionText);
        Assert.Equal(EditorChangeKind.Text, Assert.Single(editor.Changes).Kind);

        editor.SelectedCaptionText = "Hi";
        editor.UpdateCaptionTextCommand.Execute(null);
        editor.SetCaptionPlacementCommand.Execute(CaptionPlacement.Top);
        editor.SetCaptionSizeCommand.Execute(CaptionSize.Large);
        editor.ShowSelectedOverWholeCommand.Execute(null);
        var changed = Assert.Single(editor.Captions);
        Assert.Equal(("Hi", CaptionPlacement.Top, CaptionSize.Large, new TimeRange(0, DURATION_MS)),
            (changed.Text, changed.Placement, changed.Size, changed.Shown));

        editor.RemoveSelectedLookCommand.Execute(null);
        Assert.Empty(editor.Captions);
        Assert.Null(editor.SelectedLookId);
        Assert.Empty(editor.Changes);
    });

    [Fact]
    public Task Text_LetteringAndColour_PickedBeforeAdding_ChangedAfter_AndUndoneAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Mark(editor, 500, 1_500);
        editor.NewCaptionText = "Sale";
        editor.NewCaptionFont = editor.CaptionFontChoices.Single(choice => choice.Value == CaptionFont.Poster);
        editor.NewCaptionColor = editor.CaptionColorChoices.Single(choice => choice.Value == CaptionColor.Yellow);
        editor.AddCaptionCommand.Execute(null);
        var caption = Assert.Single(editor.Captions);
        Assert.Equal((CaptionFont.Poster, CaptionColor.Yellow), (caption.Font, caption.Color));
        Assert.Equal(CaptionFont.Poster, editor.SelectedCaptionFontChoice?.Value);
        Assert.Equal(CaptionColor.Yellow, editor.SelectedCaptionColorChoice?.Value);

        editor.SelectedCaptionFontChoice = editor.CaptionFontChoices.Single(choice => choice.Value == CaptionFont.Classic);
        editor.SelectedCaptionColorChoice = editor.CaptionColorChoices.Single(choice => choice.Value == CaptionColor.White);
        var changed = Assert.Single(editor.Captions);
        Assert.Equal((CaptionFont.Classic, CaptionColor.White), (changed.Font, changed.Color));
        Assert.Equal(CaptionFont.Classic, editor.SelectedCaptionFontChoice?.Value);

        editor.UndoCommand.Execute(null);
        editor.UndoCommand.Execute(null);
        var undone = Assert.Single(editor.Captions);
        Assert.Equal((CaptionFont.Poster, CaptionColor.Yellow), (undone.Font, undone.Color));
        Assert.Equal(EditorChangeKind.Text, Assert.Single(editor.Changes).Kind);
    });

    [Fact]
    public Task Fades_AreChanges_TheirXTurnsThemOff_AndTheSaveCarriesEveryLookAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        editor.FadeIn = true;
        editor.FadeOut = true;
        Assert.Equal([EditorChangeKind.FadeIn, EditorChangeKind.FadeOut], editor.Changes.Select(change => change.Kind));

        editor.RemoveChangeCommand.Execute(editor.Changes[0]);
        Assert.False(editor.FadeIn);
        Assert.True(editor.FadeOut);

        editor.AddHiddenArea(new PictureRect(0.1, 0.1, 0.3, 0.3));
        editor.SetCrop(new PictureRect(0, 0, 0.5, 0.5));
        editor.NewCaptionText = "Title";
        editor.AddCaptionCommand.Execute(null);
        Assert.True(editor.CanSave);
        await editor.SaveCommand.ExecuteAsync(null);

        var looks = Assert.Single(service.Saves).Edits.Looks;
        Assert.Equal((1, 1, false, true), (looks.Hidden.Count, looks.Captions.Count, looks.FadeIn, looks.FadeOut));
        Assert.Equal(new PictureRect(0, 0, 0.5, 0.5), looks.Crop);
    });

    [Fact]
    public Task Escape_LeavesTheToolFirst_ThenLetsGoOfTheLook_ThenTheMarksAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.AddHiddenArea(new PictureRect(0.1, 0.1, 0.3, 0.3));
        Mark(editor, 500, 1_000);
        editor.StartCropCommand.Execute(null);
        var closeAsked = false;
        editor.CloseRequested += (_, _) => closeAsked = true;

        editor.DismissCommand.Execute(null);
        Assert.Equal(PictureEditMode.None, editor.PictureMode);
        editor.SelectLook(editor.HiddenAreas[0].Id);
        editor.DismissCommand.Execute(null);
        Assert.Null(editor.SelectedLookId);
        Assert.True(editor.HasSelection);
        editor.DismissCommand.Execute(null);
        Assert.False(editor.HasSelection);
        Assert.False(closeAsked);
        Assert.Single(editor.HiddenAreas);
    });

    /// <summary>A waveform at half volume everywhere but the given stretches, which are silent, in 5 ms buckets.</summary>
    private static AudioPeaks PeaksQuietBetween(params TimeRange[] quiet)
    {
        var count = (int)(DURATION_MS / 5);
        var minimums = new float[count];
        var maximums = new float[count];
        for (var bucket = 0; bucket < count; bucket++)
        {
            var ms = bucket * 5L;
            var loud = !quiet.Any(range => ms >= range.StartMs && ms < range.EndMs);
            (minimums[bucket], maximums[bucket]) = loud ? (-0.5f, 0.5f) : (0f, 0f);
        }

        return new AudioPeaks(minimums, maximums, DURATION_MS);
    }

    private static string SelectionAfter(VideoEditorViewModel editor, long inMs, long outMs)
    {
        Mark(editor, inMs, outMs);
        return editor.SelectionText;
    }

    private static void Mark(VideoEditorViewModel editor, long inMs, long outMs)
    {
        editor.SeekTo(inMs);
        editor.MarkInCommand.Execute(null);
        editor.SeekTo(outMs);
        editor.MarkOutCommand.Execute(null);
    }

    /// <summary>Presses play, then moves the clock a step at a time, letting one tick land per step, until it stops.</summary>
    private static async Task PlayToTheEndAsync(VideoEditorViewModel editor, FakeEditService service)
    {
        editor.TogglePlayCommand.Execute(null);
        while (editor.IsPlaying)
        {
            var before = editor.PositionMs;
            service.Time.Advance(TimeSpan.FromMilliseconds(PLAY_STEP_MS));
            await TestWait.UntilAsync(() => editor.PositionMs != before || !editor.IsPlaying, "a playback tick");
        }
    }

    private static async Task LoadAsync(VideoEditorViewModel editor)
    {
        await editor.LoadCommand.ExecuteAsync(null);
        await TestWait.UntilAsync(() => editor.Preview != null);
    }

    private static Task RunAsync(
        Func<VideoEditorViewModel, FakeEditService, Task> body,
        bool canPlay = true,
        IReadOnlyCollection<string>? existingNames = null,
        bool mp4 = false,
        string sourceName = SOURCE_NAME) =>
        _session.Value.Dispatch(
            async () =>
            {
                SkiaImageCodec codec = new();
                FakeEditService service = new(new FakeFrameSource(codec, canPlay));
                Attachment source = new()
                {
                    DisplayName = sourceName,
                    Kind = AttachmentKind.Recording,
                    FileName = mp4 ? "source.mp4" : "source.nxrec",
                    ContentType = mp4 ? AppConstants.MP4_CONTENT_TYPE : AppConstants.RECORDING_CONTENT_TYPE,
                    ByteSize = SOURCE_BYTES
                };
                using VideoEditorViewModel editor = new(
                    source,
                    Guid.NewGuid(),
                    service,
                    codec,
                    attachment =>
                    {
                        if (service.FailAdding)
                        {
                            throw new IOException("The note could not be refreshed.");
                        }

                        service.Added.Add(attachment);
                        return Task.CompletedTask;
                    },
                    () => existingNames ?? [SOURCE_NAME],
                    service.Dialogs,
                    NullLogSink.Instance,
                    service.Time);
                await body(editor, service);
                return true;
            },
            CancellationToken.None);

    /// <summary>Serves the same tiny JPEG at every moment and records which moments were asked for.</summary>
    private sealed class FakeFrameSource(SkiaImageCodec codec, bool canPlay) : IVideoFrameSource
    {
        public const long STEP_MS = 100;

        private readonly byte[] _jpeg = codec.EncodeJpeg(new byte[EDGE * EDGE * 4], EDGE, EDGE, EDGE * 4, quality: 80, maxLongEdge: 0);

        public List<long> Requests { get; } = [];

        public TaskCompletionSource? Gate { get; set; }

        /// <summary>A moment whose frame fails its checksum, as a damaged .nxrec frame does.</summary>
        public long? DamagedAt { get; set; }

        public bool IsFetching { get; private set; }

        public bool Disposed { get; private set; }

        public long DurationMs => DURATION_MS;

        public int Width => EDGE;

        public int Height => EDGE;

        public bool CanPlay => canPlay;

        /// <summary>When set, how long each picture stays on screen, as a .nxrec's frames do; otherwise every moment differs.</summary>
        public long? FrameSpanMs { get; set; }

        public long StepMs(long fromMs, int direction) => Math.Clamp(fromMs + (direction * STEP_MS), 0, DURATION_MS);

        public long FrameKeyAt(long positionMs) => FrameSpanMs is { } span ? positionMs / span : positionMs;

        /// <summary>True once a picture was asked for on the UI thread, where an MP4 grab would freeze the window.</summary>
        public bool FetchedOnUiThread { get; private set; }

        public async Task<byte[]> GetFrameAsync(long positionMs, CancellationToken cancellationToken)
        {
            FetchedOnUiThread |= Dispatcher.UIThread.CheckAccess();
            Requests.Add(positionMs);
            IsFetching = true;
            try
            {
                if (Gate != null)
                {
                    await Gate.Task.WaitAsync(cancellationToken);
                }

                if (positionMs == DamagedAt)
                {
                    throw new RecordingFormatException("Frame checksum mismatch.", 0);
                }

                return _jpeg;
            }
            finally
            {
                IsFetching = false;
            }
        }

        public void Dispose() => Disposed = true;
    }

    /// <summary>Opens the fake source and records saves; can refuse, fail or hold a save until cancelled.</summary>
    private sealed class FakeEditService(FakeFrameSource frames) : IRecordingEditService
    {
        private readonly EditedNameReservations _names = new();

        public FakeFrameSource Frames => frames;

        /// <summary>The editor's dialogs; every question is answered "keep editing".</summary>
        public ScriptedDialogs Dialogs { get; } = new() { ConfirmAnswer = false };

        /// <summary>The editor's playback time, which moves only when a test advances it.</summary>
        public ManualTimeProvider Time { get; } = new();

        public string? OpenFailure { get; set; }

        /// <summary>An edit kept from before, opened with the recording; edits are kept only while one is set.</summary>
        public EditDecisionList? KeptEdit { get; set; }

        public bool KeepsEdits => KeptEdit != null;

        public string? SaveFailure { get; set; }

        public TaskCompletionSource? HoldSave { get; set; }

        /// <summary>Holds making an added clip until set, so a test can change the edit meanwhile; null: no clips.</summary>
        public TaskCompletionSource? HoldClip { get; set; }

        public async Task<(string Segment, long LengthMs)> MakeClipAsync(
            Attachment source, ClipChoice clip, long recordingDurationMs, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            if (HoldClip == null)
            {
                throw new RecordingEditException(ClipReel.NOT_A_CLIP_MESSAGE);
            }

            await HoldClip.Task.WaitAsync(cancellationToken);
            return ("clip.mp4", clip.LengthMs ?? 1_000);
        }

        /// <summary>Every stretch of the working video asked for as a copy, for a duplicated clip.</summary>
        public List<TimeRange> Excerpts { get; } = [];

        public async Task<(string Segment, long LengthMs)> MakeExcerptAsync(
            Attachment source, EditDecisionList edits, TimeRange range, IProgress<double>? progress, CancellationToken cancellationToken)
        {
            if (HoldClip == null)
            {
                throw new RecordingEditException(ClipReel.NOT_A_CLIP_MESSAGE);
            }

            await HoldClip.Task.WaitAsync(cancellationToken);
            Excerpts.Add(range);
            return ("copy.mp4", range.LengthMs);
        }

        /// <summary>Makes adding the saved edit's tile fail, after the file itself was written.</summary>
        public bool FailAdding { get; set; }

        public List<(EditDecisionList Edits, string Name)> Saves { get; } = [];

        public List<Attachment> Added { get; } = [];

        public List<VideoSaveOptions> SavedOptions { get; } = [];

        /// <summary>Every still saved: its name and its bytes.</summary>
        public List<(string Name, byte[] Png)> SavedFrames { get; } = [];

        public string? FrameFailure { get; set; }

        public Task<Attachment> SaveFrameAsync(Guid noteId, string displayName, byte[] png, CancellationToken cancellationToken)
        {
            if (FrameFailure != null)
            {
                throw new RecordingEditException(FrameFailure);
            }

            SavedFrames.Add((displayName, png));
            return Task.FromResult(new Attachment
            {
                NoteId = noteId,
                DisplayName = displayName,
                Kind = AttachmentKind.Image,
                FileName = "frame.png",
                ContentType = "image/png"
            });
        }

        public Task<EditDecisionList?> LoadKeptEditAsync(Attachment source, long recordingDurationMs, CancellationToken cancellationToken) =>
            Task.FromResult(KeptEdit);

        public EditedNameReservation ReserveEditedName(string originalDisplayName, IReadOnlyCollection<string> existingNames) =>
            _names.Reserve(originalDisplayName, existingNames);

        public EditedNameReservation ReserveName(string wantedName, IReadOnlyCollection<string> existingNames) =>
            _names.ReserveAs(wantedName, existingNames);

        /// <summary>The export name kept with <see cref="KeptEdit"/>, opened with it.</summary>
        public string? KeptExportName { get; set; }

        /// <summary>Every edit kept as it was made, with the export name kept beside it.</summary>
        public List<(EditDecisionList Edits, string? ExportName)> Kept { get; } = [];

        public Task<string?> LoadKeptExportNameAsync(Attachment source, CancellationToken cancellationToken) => Task.FromResult(KeptExportName);

        /// <summary>The tracks locked with <see cref="KeptEdit"/>, opened with it.</summary>
        public IReadOnlyList<SequenceTrackKind> KeptLockedTracks { get; set; } = [];

        /// <summary>The tracks locked when the edit was last kept.</summary>
        public IReadOnlyCollection<SequenceTrackKind> LastLockedTracks { get; private set; } = [];

        public Task<IReadOnlyList<SequenceTrackKind>> LoadKeptLockedTracksAsync(Attachment source, CancellationToken cancellationToken) =>
            Task.FromResult(KeptLockedTracks);

        public Task KeepEditAsync(
            Attachment source, EditDecisionList edits, string? exportName, CancellationToken cancellationToken, IReadOnlyCollection<SequenceTrackKind>? lockedTracks = null)
        {
            Kept.Add((edits, exportName));
            LastLockedTracks = lockedTracks ?? [];
            return Task.CompletedTask;
        }

        public Task<IVideoFrameSource> OpenPreviewAsync(Attachment attachment, CancellationToken cancellationToken) =>
            OpenFailure == null
                ? Task.FromResult<IVideoFrameSource>(frames)
                : throw new RecordingEditException(OpenFailure);

        public async Task<Attachment> SaveAsync(
            Attachment source,
            EditDecisionList edits,
            VideoSaveOptions options,
            Guid noteId,
            string displayName,
            IProgress<double>? progress,
            CancellationToken cancellationToken)
        {
            Saves.Add((edits, displayName));
            SavedOptions.Add(options);
            if (SaveFailure != null)
            {
                throw new RecordingEditException(SaveFailure);
            }

            if (HoldSave != null)
            {
                await HoldSave.Task.WaitAsync(cancellationToken);
            }

            progress?.Report(1);
            return new Attachment
            {
                NoteId = noteId,
                DisplayName = displayName,
                Kind = source.Kind,
                FileName = "edited.nxrec",
                ContentType = source.ContentType
            };
        }
    }
}
