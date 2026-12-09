using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Title and end cards from the Text tab: where they go, their words, Changes, and undo.</summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task Cards_AddedWithThePlayheadElsewhere_MoveThePlayheadOntoTheCardAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.SeekTo(editor.DurationMs - 100);

            // A title card goes over the start: the picture shows it, risen into place, rather than the moment left behind.
            editor.NewCaptionText = "Summer in Lisbon";
            editor.AddTitleCardCommand.Execute(null);
            var title = Assert.Single(editor.Edits!.Looks.Captions);
            Assert.InRange(editor.PositionMs, title.Shown.StartMs + 1, title.Shown.EndMs - 1);

            editor.DeselectLookCommand.Execute(null);
            editor.SeekTo(0);
            editor.AddEndCardCommand.Execute(null);
            var end = editor.Edits!.Looks.Captions[1];
            Assert.InRange(editor.PositionMs, end.Shown.StartMs + 1, end.Shown.EndMs - 1);
        });

    [Fact]
    public Task KeepOnly_PutsThePlayheadAtTheStartOfWhatIsKept_NotOnTheTrimmedEdgeAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Mark(editor, 400, 1_200);
            Assert.Equal(1_200, editor.PositionMs);

            editor.TrimToSelectionCommand.Execute(null);

            Assert.Equal([new TimeRange(400, 1_200)], editor.Edits!.Kept);
            Assert.Equal(400, editor.PositionMs);
            Assert.False(editor.IsInCut);
        });

    [Fact]
    public Task Cards_TitleOverTheStart_EndOverTheEnd_ListedAndUndoneAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Mark(editor, 0, 400);
            editor.CutSelectionCommand.Execute(null);
            Assert.True(editor.AddTitleCardCommand.CanExecute(null));

            editor.NewCaptionText = "Meet NotPad";
            editor.NewCardSubtitle = "Notes, fast";
            editor.AddTitleCardCommand.Execute(null);

            var title = Assert.Single(editor.Edits!.Looks.Captions);
            Assert.Equal(CaptionCard.Solid, title.Card);
            Assert.Equal("Notes, fast", title.Subtitle);
            Assert.Equal(0, editor.Edits!.ToResultMs(title.Shown.StartMs));
            Assert.Equal(LookAnimation.SlideUp, title.Motion.Kind);
            Assert.True(editor.IsSelectedCard);
            Assert.Equal(string.Empty, editor.NewCaptionText);
            Assert.Equal("Card “Meet NotPad”", Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Text).Title);

            // Its words and second line are changed from the picture, as one step.
            editor.SelectedCaptionSubtitle = "Notes, faster";
            Assert.True(editor.UpdateCaptionTextCommand.CanExecute(null));
            editor.UpdateCaptionTextCommand.Execute(null);
            Assert.Equal("Notes, faster", editor.Edits!.Looks.Captions[0].Subtitle);

            editor.DeselectLookCommand.Execute(null);
            editor.NewCardStyle = editor.CardStyleChoices[1];
            editor.AddEndCardCommand.Execute(null);
            var end = editor.Edits!.Looks.Captions[1];
            Assert.Equal(VideoEditorViewModel.DEFAULT_END_CARD_TEXT, end.Text);
            Assert.Equal(CaptionCard.Blurred, end.Card);
            var shown = LookPoses.ShownInResult(editor.Edits!, end.Shown)!.Value;
            Assert.Equal(editor.Edits!.ResultDurationMs, shown.EndMs);
            var wanted = Math.Min(PictureLooks.CARD_MS, editor.Edits!.ResultDurationMs);
            Assert.InRange(shown.EndMs - shown.StartMs, wanted - 50, wanted + 50);
            Assert.Contains(editor.Changes, change => change.Title == "Card “Thanks for watching”" && change.Detail.StartsWith("Blurred", StringComparison.Ordinal));

            editor.UndoCommand.Execute(null);
            editor.UndoCommand.Execute(null);
            Assert.Equal("Notes, fast", Assert.Single(editor.Edits!.Looks.Captions).Subtitle);
            editor.RemoveChangeCommand.Execute(editor.Changes.Single(change => change.Kind == EditorChangeKind.Text));
            Assert.Empty(editor.Edits!.Looks.Captions);
        });

    [Fact]
    public Task Headline_HasASecondLine_ChangedFromThePicture_AndKeepsItsPlaceAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            Assert.False(editor.IsNewHeadline);
            editor.NewCaptionStyle = editor.CaptionStyleChoices[1];
            Assert.True(editor.IsNewHeadline);
            editor.NewCaptionText = "Todos in your text";
            editor.NewCaptionSubtitle = "Ctrl+Enter ticks a line";
            editor.AddCaptionCommand.Execute(null);

            var headline = Assert.Single(editor.Edits!.Looks.Captions);
            Assert.Equal(CaptionCard.Headline, headline.Card);
            Assert.Equal("Ctrl+Enter ticks a line", headline.Subtitle);
            Assert.Equal(string.Empty, editor.NewCaptionSubtitle);
            Assert.True(editor.SelectedCaptionHasSubtitle);
            Assert.False(editor.IsSelectedCard);
            Assert.Equal("Headline “Todos in your text”", Assert.Single(editor.Changes, change => change.Kind == EditorChangeKind.Text).Title);

            editor.SelectedCaptionSubtitle = "Ctrl+Enter ticks it off";
            editor.UpdateCaptionTextCommand.Execute(null);
            Assert.Equal("Ctrl+Enter ticks it off", editor.Edits!.Looks.Captions[0].Subtitle);
            editor.SelectedCaptionPlacementChoice = editor.CaptionPlacementChoices[0];
            Assert.Equal(CaptionPlacement.Top, editor.Edits!.Looks.Captions[0].Placement);
            editor.UndoCommand.Execute(null);
            editor.UndoCommand.Execute(null);
            Assert.Equal("Ctrl+Enter ticks a line", editor.Edits!.Looks.Captions[0].Subtitle);
        });
}
