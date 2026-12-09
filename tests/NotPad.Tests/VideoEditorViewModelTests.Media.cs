using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels;
using NotPad.ViewModels.Media;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The media panel: its tabs and tiles, the Changes tab counting the changes, and a tile's "+" or drop adding to the
/// track it belongs on (and nowhere else), each one undo step.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task Media_OffersEveryKindOfTile_OnItsTabAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var media = editor.Media;

            Assert.Equal(
                [MediaTab.Media, MediaTab.Audio, MediaTab.Text, MediaTab.Transitions, MediaTab.Effects, MediaTab.Changes],
                media.Tabs.Select(tab => tab.Value));
            Assert.Equal(MediaTab.Media, media.SelectedTab);
            Assert.Equal(MediaAssetKind.ImportClip, Assert.Single(media.Clips).Kind);
            Assert.Equal([MediaAssetKind.MusicFile, MediaAssetKind.VoiceFile, MediaAssetKind.RecordVoice], media.AudioAssets.Select(asset => asset.Kind));
            Assert.Equal(editor.CaptionStyleChoices.Count + 2, media.TextStyles.Count);
            Assert.Equal([MediaAssetKind.TitleCard, MediaAssetKind.EndCard], media.TextStyles.TakeLast(2).Select(asset => asset.Kind));
            Assert.DoesNotContain(media.Transitions, asset => asset.Payload is TransitionKind.None);
            Assert.Equal(3, media.Transitions.Count);
            Assert.Equal(
                [MediaAssetKind.Blur, MediaAssetKind.BlackBox, MediaAssetKind.Arrow, MediaAssetKind.Box, MediaAssetKind.Zoom],
                media.Effects.Select(asset => asset.Kind));
            Assert.All(media.Effects, asset => Assert.Equal(SequenceTrackKind.Effects, asset.Target));
            Assert.Empty(media.AssetsOf(MediaTab.Changes));

            Assert.Equal("Changes", media.ChangesTabText);
            Mark(editor, 1_000, 2_000);
            editor.CutSelectionCommand.Execute(null);
            Assert.Equal("Changes (1)", media.ChangesTabText);

            media.ShowTabCommand.Execute(MediaTab.Effects);
            Assert.Equal(MediaTab.Effects, media.SelectedTab);
        });

    [Fact]
    public Task Media_AddingText_PutsItAtThePlayhead_Selected_AndADropOnAnotherTrackIsRefusedAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var media = editor.Media;
            var lowerThird = media.TextStyles.First(asset => asset.Payload is CaptionCard.LowerThird);
            Assert.False(await editor.Timeline.DropAssetAsync(lowerThird, SequenceTrackKind.Effects, 0));
            editor.SeekTo(1_000);

            await media.AddCommand.ExecuteAsync(lowerThird);

            var caption = Assert.Single(editor.Edits!.Looks.Captions);
            Assert.Equal((CaptionCard.LowerThird, new TimeRange(1_000, DURATION_MS)), (caption.Card, caption.Shown));
            Assert.Equal(caption.Id, editor.SelectedLookId);
            Assert.Equal(caption.Id, editor.Timeline.SelectedClip?.Id);
        });

    [Fact]
    public Task Media_ATransitionTile_GoesOnTheNearestCutAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(1_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            editor.SeekTo(2_000);
            editor.SplitAtPlayheadCommand.Execute(null);
            var crossfade = editor.Media.Transitions.First(asset => asset.Payload is TransitionKind.Crossfade);

            Assert.True(await editor.Timeline.DropAssetAsync(crossfade, SequenceTrackKind.Video, 1_900));

            var transition = Assert.Single(editor.Edits!.Transitions);
            Assert.Equal((2_000L, TransitionKind.Crossfade), (transition.AtMs, transition.Kind));
        },
        mp4: true);

    [Fact]
    public Task Media_ABlackBox_StartsDrawingOverAFewSecondsFromTheDrop_ThenIsHiddenSolidAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var blackBox = editor.Media.Effects.First(asset => asset.Kind == MediaAssetKind.BlackBox);

            Assert.True(await editor.Timeline.DropAssetAsync(blackBox, SequenceTrackKind.Effects, 500));

            Assert.Equal(PictureEditMode.Hide, editor.PictureMode);
            Assert.Equal((500L, DURATION_MS), (editor.InMs!.Value, editor.OutMs!.Value));
            Assert.Empty(editor.Edits!.Looks.Hidden);
        });

    [Fact]
    public Task Media_ClipsLoadingOneByOne_KeepTheTilesAlreadyShownAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var media = editor.Media;
            ClipChoiceItem Item(string name) => new(new ClipChoice(name, name + ".mp4", ClipKind.Video, 1_000), name, string.Empty);

            editor.ClipChoices.Add(Item("one"));
            var first = media.Clips[1];
            editor.ClipChoices.Add(Item("two"));
            editor.ClipChoices.Insert(0, Item("zero"));

            Assert.Equal(["zero", "one", "two"], media.Clips.Skip(1).Select(asset => asset.Name));
            Assert.Same(first, media.Clips[2]);
            Assert.Equal(MediaAssetKind.ImportClip, media.Clips[0].Kind);

            editor.ClipChoices.RemoveAt(0);
            Assert.Same(first, media.Clips[1]);
            editor.ClipChoices.Clear();
            Assert.Equal(MediaAssetKind.ImportClip, Assert.Single(media.Clips).Kind);
        });

    [Fact]
    public Task Media_ClipPictures_AreKept_ButNoMoreThanTheCap_OnceTheirTilesAreGoneAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            var media = editor.Media;
            ClipChoiceItem Item(int number) => new(new ClipChoice($"clip {number}", $"clip{number}.mp4", ClipKind.Video, 1_000), $"clip {number}", string.Empty);
            var many = MediaPanelViewModel.MAX_THUMBNAILS + 20;

            // Every tile shown keeps its picture, however many there are.
            for (var number = 0; number < many; number++)
            {
                editor.ClipChoices.Add(Item(number));
            }

            Assert.Equal(many, media.KeptThumbnails);

            // Once their tiles are gone, the oldest go until the cap is reached again.
            editor.ClipChoices.Clear();
            editor.ClipChoices.Add(Item(many));
            await TestWait.UntilAsync(() => media.KeptThumbnails <= MediaPanelViewModel.MAX_THUMBNAILS);
            Assert.Equal(MediaPanelViewModel.MAX_THUMBNAILS, media.KeptThumbnails);
        });
}
