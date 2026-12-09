using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels;
using NotPad.ViewModels.Inspector;
using NotPad.ViewModels.Timeline;
using NotPad.Views.Controls;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The timeline control a major editor has, on a real editor: the ruler seeks in result time, a click selects just the
/// clip under it, and the drags (move, trim, fade, volume), the razor, a cut's click and the right-click menu each do
/// what the timeline's view-model does, as one undo step.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    private const double TRACK_WIDTH = 600;

    [Theory]
    [InlineData(0)]
    [InlineData(1_234)]
    [InlineData(3_000)]
    public void TrackTimeline_MsAtX_RoundTripsXAtMs(double ms)
    {
        TimelineViewport viewport = new();
        viewport.Reset(DURATION_MS);

        Assert.Equal(ms, TrackTimeline.MsAtX(TrackTimeline.XAtMs(ms, TRACK_WIDTH, viewport), TRACK_WIDTH, viewport), 3);
        Assert.Equal(0, TrackTimeline.MsAtX(-50, TRACK_WIDTH, viewport));
        Assert.Equal(DURATION_MS, TrackTimeline.MsAtX(TRACK_WIDTH + 50, TRACK_WIDTH, viewport));
    }

    [Fact]
    public void TrackTimeline_RulerStep_IsTheSmallestNiceStepWithRoomForALabel_AndPicturesFillTheirCell()
    {
        Assert.Equal(1_000, TrackTimeline.RulerStepMs(600, 5_000));
        Assert.Equal(100, TrackTimeline.RulerStepMs(600, 200));
        Assert.Equal(new Rect(40, 0, 80, 90), TrackTimeline.CropToFill(new Size(160, 90), new Size(8, 9)));
    }

    [Fact]
    public Task TrackTimeline_RulerClickAndDrag_MoveThePlayheadInResultTimeAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            Mark(editor, 1_000, 2_000);
            editor.CutSelectionCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();

            var ruler = At(window, control, 1_500, TimelineMetrics.RULER_HEIGHT / 2);
            window.MouseDown(ruler, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(ruler, MouseButton.Left, RawInputModifiers.None);

            // 1.5 s into the result is 2.5 s into the recording: the second removed is skipped.
            Assert.InRange(editor.PositionMs, 2_470, 2_530);
            Assert.InRange(editor.PlayheadResultMs, 1_470, 1_530);

            window.MouseDown(At(window, control, 200, 5), MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(At(window, control, 600, 5), RawInputModifiers.LeftMouseButton);
            Assert.InRange(editor.PositionMs, 570, 630);
            window.MouseUp(At(window, control, 600, 5), MouseButton.Left, RawInputModifiers.None);
        });

    [Fact]
    public Task TrackTimeline_ClickOnAClip_SelectsJustThatClip_WithNoMarks_AndDeleteRemovesItAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            SplitIntoThree(editor);
            Dispatcher.UIThread.RunJobs();
            var timeline = editor.Timeline;

            Click(window, control.TranslatePoint(control.PointAt(SequenceTrackKind.Video, 1_500), window)!.Value);

            Assert.Equal(new TimeRange(1_000, 2_000), timeline.SelectedClip?.Part?.Source);
            Assert.Equal(new TimeRange(1_000, 2_000), editor.SelectedPart);
            Assert.Null(editor.InMs);
            Assert.Null(editor.OutMs);
            Assert.True(editor.HasSelection);

            // The playhead stays put: a click on a clip selects, as in every major editor.
            Assert.Equal(2_000, editor.PositionMs);

            timeline.DeleteCommand.Execute(null);
            Assert.Equal([new TimeRange(0, 1_000), new TimeRange(2_000, DURATION_MS)], editor.Edits!.Kept);
            Assert.Equal(2, timeline.TrackOf(SequenceTrackKind.Video).Clips.Count);
            Assert.Null(editor.SelectedPart);

            // A click on an empty stretch lets go and moves the playhead there.
            Click(window, control.TranslatePoint(control.PointAt(SequenceTrackKind.Text, 500), window)!.Value);
            Assert.Null(timeline.SelectedClip);
            Assert.InRange(editor.PositionMs, 470, 530);
        });

    [Fact]
    public Task TrackTimeline_DragAClipsEnd_TrimsIt_AndDragItsMiddle_MovesIt_EachOneStepAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            SplitIntoThree(editor);
            Dispatcher.UIThread.RunJobs();
            var timeline = editor.Timeline;
            timeline.IsSnapping = false;
            var last = timeline.TrackOf(SequenceTrackKind.Video).Clips[2];
            var edge = ClipEdgePoint(window, control, last, ClipEdge.End);

            Drag(window, edge, edge.WithX(edge.X - (control.XAt(DURATION_MS) - control.XAt(2_500))));

            Assert.InRange(editor.Edits!.Kept[^1].EndMs, 2_450, 2_550);
            Assert.True(editor.UndoCommand.CanExecute(null));

            // The middle clip dragged before the first plays first.
            var middle = timeline.TrackOf(SequenceTrackKind.Video).Clips[1];
            var from = control.TranslatePoint(control.PointAt(SequenceTrackKind.Video, 1_500), window)!.Value;
            Drag(window, from, from.WithX(control.TranslatePoint(new Point(control.XAt(100), 0), window)!.Value.X));

            Assert.Equal(new TimeRange(1_000, 2_000), editor.Edits!.PartOrder[0]);
            Assert.Equal(new TimeRange(1_000, 2_000), timeline.SelectedClip?.Part?.Source);
            Assert.Same(middle, timeline.TrackOf(SequenceTrackKind.Video).Clips[0]);
        });

    [Fact]
    public Task TrackTimeline_SoundLine_SetsTheVolume_AndItsCornerFadesItAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            var timeline = editor.Timeline;
            var sound = Assert.Single(timeline.TrackOf(SequenceTrackKind.RecordingSound).Clips);
            var rect = control.ClipRect(sound);
            var line = new Point(control.XAt(1_500), control.GainY(sound, 1));
            Drag(window, control.TranslatePoint(line, window)!.Value, control.TranslatePoint(line.WithY(control.GainY(sound, 0.5)), window)!.Value);

            Assert.Equal(0.5, editor.Edits!.VolumeAt(1_500), 1);

            var handle = control.FadeHandle(sound, ClipEdge.Start);
            Drag(window, control.TranslatePoint(handle, window)!.Value, control.TranslatePoint(handle.WithX(control.XAt(500)), window)!.Value);

            Assert.InRange(editor.Edits!.PartFadeAt(0, FadeEdge.In)?.LengthMs ?? 0, 400, 600);
            Assert.True(rect.Height > 0);
        });

    [Fact]
    public Task TrackTimeline_VoiceAndMusic_KeepTheirMoveTrimAndVolumeAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            var timeline = editor.Timeline;
            timeline.IsSnapping = false;
            var voice = Assert.Single(timeline.TrackOf(SequenceTrackKind.Voice).Clips);
            var from = control.TranslatePoint(new Point(control.XAt(800), control.ClipRect(voice).Bottom - 3), window)!.Value;
            Drag(window, from, from.WithX(from.X + (control.XAt(1_300) - control.XAt(800))));

            Assert.InRange(Assert.Single(editor.Edits!.Voices).AtResultMs, 950, 1_050);

            voice = Assert.Single(timeline.TrackOf(SequenceTrackKind.Voice).Clips);
            var end = ClipEdgePoint(window, control, voice, ClipEdge.End);
            Drag(window, end, end.WithX(end.X - (control.XAt(1_000) - control.XAt(500))));
            Assert.InRange(Assert.Single(editor.Edits!.Voices).LengthMs, 450, 550);

            var music = Assert.Single(timeline.TrackOf(SequenceTrackKind.Music).Clips);
            var line = new Point(control.XAt(1_500), control.GainY(music, music.Item.Gain));
            Drag(window, control.TranslatePoint(line, window)!.Value, control.TranslatePoint(line.WithY(control.GainY(music, 0.8)), window)!.Value);
            Assert.Equal(0.8, editor.Edits!.Music!.Volume, 1);
        },
        EditDecisionList.Whole(DURATION_MS)
            .WithVoice(new VoiceOver(Guid.NewGuid(), "voice.wav", "Voice", 1_000, 500, FileLengthMs: 1_000))
            .WithMusic(new BackgroundMusic("music.wav", "Music", 2_000)));

    [Fact]
    public Task TrackTimeline_Razor_SplitsWhereClicked_AndACutClickSelectsItAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            var timeline = editor.Timeline;
            timeline.IsSnapping = false;
            timeline.RazorToolCommand.Execute(null);

            Click(window, control.TranslatePoint(control.PointAt(SequenceTrackKind.Video, 1_200), window)!.Value);

            Assert.Equal(2, timeline.TrackOf(SequenceTrackKind.Video).Clips.Count);
            Assert.InRange(Assert.Single(editor.Edits!.SplitPoints), 1_150, 1_250);

            timeline.SelectToolCommand.Execute(null);
            var cut = Assert.Single(timeline.Layout.Cuts);
            var top = control.TrackRect(SequenceTrackKind.Video).Top;
            Click(window, control.TranslatePoint(new Point(control.XAt(cut.AtResultMs), top + 4), window)!.Value);

            Assert.Equal(cut, timeline.SelectedCut);
            Assert.Null(timeline.SelectedClip);
        });

    [Fact]
    public Task TrackTimeline_RightClick_SelectsTheClip_AndReadiesItsMenu_WithoutMovingThePlayheadAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            SplitIntoThree(editor);
            Dispatcher.UIThread.RunJobs();
            var timeline = editor.Timeline;
            var asked = 0;
            control.MenuRequested += (_, _) => asked++;
            var before = editor.PositionMs;

            var point = control.TranslatePoint(control.PointAt(SequenceTrackKind.Video, 500), window)!.Value;
            window.MouseDown(point, MouseButton.Right, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Right, RawInputModifiers.None);

            Assert.Equal(1, asked);
            Assert.Equal(TimelineMenuTarget.Part, timeline.MenuTarget);
            Assert.Equal(new TimeRange(0, 1_000), timeline.SelectedClip?.Part?.Source);
            Assert.Equal(before, editor.PositionMs);
            Assert.True(editor.KeepHereCommand.CanExecute(null));
        });

    [Fact]
    public Task TrackTimeline_CtrlWheel_ZoomsAboutThePointer_AndTheFilmstripIsAskedForPicturesAsync() => RunTrackAsync(
        (window, control, editor) =>
        {
            var timeline = editor.Timeline;
            var point = control.TranslatePoint(control.PointAt(SequenceTrackKind.Video, 1_500), window)!.Value;

            window.MouseWheel(point, new Vector(0, 1), RawInputModifiers.Control);

            Assert.True(timeline.Viewport.IsZoomed);
            Assert.True(timeline.ZoomLevel > 0);
            Assert.InRange(control.MsAt(window.TranslatePoint(point, control)!.Value.X), 1_400, 1_600);

            using (window.CaptureRenderedFrame())
            {
                Assert.NotEmpty(control.WantedThumbnails);
            }

            timeline.ZoomLevel = 0;
            Assert.False(timeline.Viewport.IsZoomed);
        });

    [Fact]
    public Task Timeline_SWithTextSelected_SplitsTheText_NotTheVideo_AsOneUndoStepAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var timeline = editor.Timeline;
            editor.SeekTo(500);
            editor.NewCaptionText = "Hello";
            editor.AddCaptionCommand.Execute(null);
            var original = Assert.Single(editor.Captions);
            timeline.Select(Assert.Single(timeline.TrackOf(SequenceTrackKind.Text).Clips));

            editor.SeekTo(1_500);
            timeline.SplitCommand.Execute(null);

            Assert.Single(editor.Segments);
            Assert.Equal(
                [new TimeRange(original.Shown.StartMs, 1_500), new TimeRange(1_500, original.Shown.EndMs)],
                editor.Captions.Select(caption => caption.Shown).OrderBy(shown => shown.StartMs));
            Assert.All(editor.Captions, caption => Assert.Equal("Hello", caption.Text));
            Assert.Equal(1_500, timeline.SelectedClip?.Item.Result.StartMs);

            editor.UndoCommand.Execute(null);
            Assert.Equal(original, Assert.Single(editor.Captions));

            // With the playhead at the very edge of the text, S splits the video as ever.
            timeline.Select(Assert.Single(timeline.TrackOf(SequenceTrackKind.Text).Clips));
            editor.SeekTo(original.Shown.StartMs + 50);
            timeline.SplitCommand.Execute(null);
            Assert.Equal(2, editor.Segments.Count);
            Assert.Single(editor.Captions);
        });

    [Fact]
    public Task Timeline_SplitsAndTheirUndo_SelectNoCutTheUserDidNotPickAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var timeline = editor.Timeline;

            // Splitting, undoing a split or deleting a part never puts a cut, and its transition settings, in front of the
            // user: the Inspector stays on what they had.
            SplitIntoThree(editor);
            Assert.Equal((null, InspectorSubject.Project), (timeline.SelectedCut, editor.Inspector.Subject));
            editor.UndoCommand.Execute(null);
            Assert.Equal((null, InspectorSubject.Project), (timeline.SelectedCut, editor.Inspector.Subject));
            editor.RedoCommand.Execute(null);
            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Clips[1]);
            timeline.DeleteCommand.Execute(null);
            Assert.Equal((null, InspectorSubject.Project), (timeline.SelectedCut, editor.Inspector.Subject));

            // Undoing a split before the listed join relabels it: still not a pick.
            timeline.Select(null);
            editor.SeekTo(500);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.UndoCommand.Execute(null);
            Assert.Equal((null, InspectorSubject.Project), (timeline.SelectedCut, editor.Inspector.Subject));

            // A cut the user picked stays picked through an unrelated edit.
            timeline.SelectCut(timeline.Layout.Cuts[0]);
            var picked = timeline.SelectedCut?.JoinSourceMs;
            Assert.NotNull(picked);
            editor.FadeIn = true;
            Assert.Equal(picked, timeline.SelectedCut?.JoinSourceMs);
        });

    [Fact]
    public Task Timeline_JoinPickedInTheEditor_SelectsItsCut_UnlessAClipIsSelectedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            SplitIntoThree(editor);
            var timeline = editor.Timeline;

            editor.SelectedJoin = editor.Joins.First(join => join.AtMs == 2_000);
            Assert.Equal(2_000, timeline.SelectedCut?.JoinSourceMs);

            timeline.Select(timeline.TrackOf(SequenceTrackKind.Video).Clips[0]);
            editor.SelectedJoin = editor.Joins.First(join => join.AtMs == 1_000);
            Assert.Null(timeline.SelectedCut);
            Assert.NotNull(timeline.SelectedClip);
        });

    [Fact]
    public Task Edits_SayWhatTheyDid_InABriefToast_AsDoUndoAndRedoAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);

            Assert.True(editor.HasToast);
            Assert.Contains("Split", editor.ToastText, StringComparison.Ordinal);

            editor.UndoCommand.Execute(null);
            Assert.StartsWith("Undone", editor.ToastText, StringComparison.Ordinal);
            editor.RedoCommand.Execute(null);
            Assert.StartsWith("Redone", editor.ToastText, StringComparison.Ordinal);
        });

    /// <summary>The window point <paramref name="y"/> down the control at <paramref name="resultMs"/>.</summary>
    private static Point At(Window window, TrackTimeline control, double resultMs, double y) =>
        control.TranslatePoint(new Point(control.XAt(resultMs), y), window)!.Value;

    /// <summary>The window point on <paramref name="clip"/>'s <paramref name="edge"/>, low down, clear of its fade handles.</summary>
    private static Point ClipEdgePoint(Window window, TrackTimeline control, TimelineClipViewModel clip, ClipEdge edge)
    {
        var rect = control.ClipRect(clip);
        return control.TranslatePoint(new Point(edge == ClipEdge.Start ? rect.Left + 1 : rect.Right - 1, rect.Bottom - 4), window)!.Value;
    }

    private static void Click(Window window, Point point)
    {
        window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Drag(Window window, Point from, Point to)
    {
        window.MouseDown(from, MouseButton.Left, RawInputModifiers.None);
        window.MouseMove(new Point((from.X + to.X) / 2, (from.Y + to.Y) / 2), RawInputModifiers.LeftMouseButton);
        window.MouseMove(to, RawInputModifiers.LeftMouseButton);
        window.MouseUp(to, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Opens an editor on <paramref name="kept"/> (or the whole recording) and hosts its timeline in a window.</summary>
    private static Task RunTrackAsync(Action<Window, TrackTimeline, VideoEditorViewModel> body, EditDecisionList? kept = null) => RunAsync(
        async (editor, service) =>
        {
            service.KeptEdit = kept;
            await LoadAsync(editor);
            TrackTimeline control = new()
            {
                Timeline = editor.Timeline,
                Filmstrip = editor.Filmstrip,
                Width = TRACK_WIDTH
            };
            Window window = new() { Width = TRACK_WIDTH + 20, Height = 400, Content = new ScrollViewer { Content = control } };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                body(window, control, editor);
            }
            finally
            {
                window.Close();
            }
        });
}
