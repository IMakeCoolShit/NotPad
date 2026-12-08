using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The Sound page's volume and fades: a selection or the whole recording made louder or quieter, a slider drag as one
/// undo step, a fade at the edges of the part under the playhead, each listed in Changes and removable on its own.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task Volume_LouderOnASelection_ChangesOnlyThatPart_AndIsListedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));
            Assert.Equal("Changes the whole recording.", editor.VolumeTargetText);

            Mark(editor, 500, 1_500);
            Assert.StartsWith("Changes the selection", editor.VolumeTargetText, StringComparison.Ordinal);
            editor.LouderCommand.Execute(null);

            Assert.Equal(141, editor.PartVolumePercent);
            Assert.Equal(1, editor.Edits!.VolumeAt(200));
            Assert.Contains("+3.0 dB", editor.PartVolumeText, StringComparison.Ordinal);
            var change = Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Volume);
            Assert.Equal("Volume 141%", change.Title);

            editor.RemoveChangeCommand.Execute(change);
            Assert.Empty(editor.Edits!.Volumes);
            Assert.DoesNotContain(editor.Changes, change => change.Kind == EditorChangeKind.Volume);
        });

    [Fact]
    public Task Volume_SliderDrag_IsOneUndoStepAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));

            editor.PartVolumePercent = 110;
            editor.PartVolumePercent = 130;
            editor.PartVolumePercent = 60;

            Assert.Equal(0.6, editor.Edits!.VolumeAt(1_000));
            editor.UndoCommand.Execute(null);
            Assert.Empty(editor.Edits!.Volumes);
        });

    [Fact]
    public Task SoundFades_AtThePartUnderThePlayhead_PressedAgainTakesThemAwayAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));
            editor.SeekTo(1_500);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.SeekTo(2_000);
            Assert.Equal("Fade in at the start: off", editor.SoundFadeInText);

            editor.FadeSoundInCommand.Execute(500L);
            editor.FadeSoundOutCommand.Execute(1_000L);

            Assert.Equal(
                [new PartSoundFade(1_500, FadeEdge.In, 500), new PartSoundFade(editor.Edits!.Kept[^1].EndMs, FadeEdge.Out, 1_000)],
                editor.Edits!.PartFades);
            Assert.StartsWith("Fade in at the start: ", editor.SoundFadeInText, StringComparison.Ordinal);
            Assert.Contains(editor.Changes, change => change.Kind == EditorChangeKind.SoundFadeIn);
            Assert.Contains(editor.Changes, change => change.Kind == EditorChangeKind.SoundFadeOut);

            editor.FadeSoundInCommand.Execute(500L);
            Assert.Single(editor.Edits!.PartFades);
            Assert.Equal("Fade in at the start: off", editor.SoundFadeInText);
        });

    [Fact]
    public Task SoundLaneDrag_SetsThePartsFade_AsOneUndoStepAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.ShowSound(new AudioPeaksResult(AudioPeaksOutcome.Read, PeaksQuietBetween()));
            var part = editor.Edits!.Segments[0];

            editor.SetPartFade(part.StartMs, FadeEdge.In, 200);
            editor.SetPartFade(part.StartMs, FadeEdge.In, 600);
            editor.SetPartVolume(part, 0.5);

            Assert.Equal(600, editor.Edits!.PartFadeAt(part.StartMs, FadeEdge.In)!.Value.LengthMs);
            Assert.Equal(0.5, editor.Edits!.VolumeAt(part.StartMs + 10));
            editor.UndoCommand.Execute(null);
            editor.UndoCommand.Execute(null);
            Assert.False(editor.Edits!.HasChanges);
        });
}
