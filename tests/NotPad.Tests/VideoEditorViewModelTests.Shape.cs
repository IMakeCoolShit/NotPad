using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>"Preview as": the picture shown in the save's shape, and a phone's frame aimed by dragging or from the playhead on.</summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task PreviewAs_Phone_ShowsThePhonesShape_AndIsWhatIsSavedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Assert.True(editor.ShowPreviewShapes);
            Assert.False(editor.IsShapePreview);

            editor.SelectedPreviewShape = editor.PreviewShapeChoices.First(choice => choice.Value == SaveShape.Tall);

            Assert.Equal(SaveShape.Tall, editor.SelectedShape.Value);
            Assert.True(editor.FillFrame);
            Assert.True(editor.IsShapePreview);
            Assert.True(editor.CanDragAim);
            Assert.True(editor.ShowPhoneSafeArea);
            Assert.Equal(0.5625, editor.AimWindow!.Value.Width, 4);

            // Filled, the frame shows on the picture with the rest darkened round it; fitted, the phone's shape alone.
            editor.FillFrame = false;
            Assert.Null(editor.AimWindow);
            await TestWait.UntilAsync(() => editor.Preview?.PixelSize.Width == 9);
            Assert.Equal(EDGE, editor.Preview!.PixelSize.Height);

            editor.SelectedPreviewShape = editor.PreviewShapeChoices.First(choice => choice.Value == SaveShape.Original);
            Assert.Equal(SaveShape.Original, editor.SelectedShape.Value);
            Assert.False(editor.IsShapePreview);
            await TestWait.UntilAsync(() => editor.Preview?.PixelSize.Width == EDGE);
        },
        mp4: true);

    [Fact]
    public Task PreviewAs_ARecordingOfItsOwn_IsNotOfferedAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);

        Assert.False(editor.ShowPreviewShapes);
        Assert.False(editor.ShowShapeBar);
    });

    [Fact]
    public Task DraggingThePicture_AimsThePartUnderThePlayhead_AsOneUndoStepAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.SelectedPreviewShape = editor.PreviewShapeChoices.First(choice => choice.Value == SaveShape.Tall);
            editor.SeekTo(2_000);

            // Dragged left by a fifth of the picture: the frame follows the pointer.
            editor.DragAim(-0.1);
            editor.DragAim(-0.2);
            Assert.Empty(editor.Edits!.Looks.Aims);
            editor.DropAim();

            var aim = Assert.Single(editor.Edits!.Looks.Aims);
            Assert.Equal(1_000, aim.AtMs);
            Assert.Equal(0.3, aim.X, 3);
            var change = Assert.Single(editor.Changes, item => item.Kind == EditorChangeKind.FrameAim);
            Assert.Equal(VideoEditorViewModel.AIM_CHANGE_TITLE, change.Title);
            Assert.Contains(VideoEditorViewModel.AIM_TITLE, editor.UndoToolTip, StringComparison.Ordinal);

            // Dragged again in the same part: the same aim moves.
            editor.DragAim(0.1);
            editor.DropAim();
            Assert.Single(editor.Edits!.Looks.Aims);

            editor.UndoCommand.Execute(null);
            Assert.Equal(aim, Assert.Single(editor.Edits!.Looks.Aims));
            editor.UndoCommand.Execute(null);
            Assert.Empty(editor.Edits!.Looks.Aims);
            editor.RedoCommand.Execute(null);

            editor.RemoveChangeCommand.Execute(editor.Changes.First(item => item.Kind == EditorChangeKind.FrameAim));
            Assert.Empty(editor.Edits!.Looks.Aims);
            Assert.DoesNotContain(editor.Changes, item => item.Kind == EditorChangeKind.FrameAim);
        },
        mp4: true);

    [Fact]
    public Task AimHere_AddsAMomentToAimFrom_AndTheFrameHolds_ThenGlidesOverJustBeforeAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SelectedPreviewShape = editor.PreviewShapeChoices.First(choice => choice.Value == SaveShape.Tall);
            editor.SeekTo(500);
            Assert.True(editor.AimHereCommand.CanExecute(null));
            editor.AimHereCommand.Execute(null);
            editor.SeekTo(2_500);
            editor.AimHereCommand.Execute(null);
            editor.DragAim(0.5);
            editor.DropAim();

            Assert.Equal([500L, 2_500L], editor.Edits!.Looks.Aims.Select(aim => aim.AtMs));
            var (first, last) = (editor.Edits.Looks.Aims[0].X, editor.Edits.Looks.Aims[1].X);
            Assert.True(last > first, $"{first} → {last}");
            Assert.Equal(first, Reframe.AimedAt(editor.Edits, 1_200)!.Value, 3);
            var gliding = Reframe.AimedAt(editor.Edits, 1_600)!.Value;
            Assert.InRange(gliding, first + 0.001, last - 0.001);
            Assert.Equal(2, editor.Changes.Count(item => item.Kind == EditorChangeKind.FrameAim));
        },
        mp4: true);

    [Fact]
    public Task SelectingALook_ShowsTheWholePictureAgainAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SelectedPreviewShape = editor.PreviewShapeChoices.First(choice => choice.Value == SaveShape.Tall);
            Assert.True(editor.IsShapePreview);

            editor.StartCropCommand.Execute(null);

            Assert.False(editor.IsShapePreview);
            Assert.False(editor.ShowShapeBar);
            await TestWait.UntilAsync(() => editor.Preview?.PixelSize.Width == EDGE);
        },
        mp4: true);
}
