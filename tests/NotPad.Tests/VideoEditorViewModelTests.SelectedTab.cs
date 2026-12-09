using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Whatever is picked on the picture or in Changes opens the Tools page that changes it, with its card.</summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task SelectingSomething_OpensThePageThatOwnsIt_FromThePictureOrChangesAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);
            editor.FitChangesToWidth(roomy: false);

            editor.NewCaptionText = "Hello";
            editor.AddCaptionCommand.Execute(null);
            var caption = editor.SelectedLookId!.Value;
            editor.NewCaptionText = "Big words";
            editor.NewCaptionStyle = editor.CaptionStyleChoices.First(choice => choice.Value == CaptionCard.Headline);
            editor.AddCaptionCommand.Execute(null);
            var headline = editor.SelectedLookId!.Value;
            editor.AddTitleCardCommand.Execute(null);
            var card = editor.SelectedLookId!.Value;
            editor.AddMark(new PictureRect(0.1, 0.1, 0.2, 0.2), MarkShape.Arrow, ArrowTip.TopLeft);
            var arrow = editor.SelectedLookId!.Value;
            editor.AddMark(new PictureRect(0.5, 0.5, 0.2, 0.2), MarkShape.Box, default);
            var box = editor.SelectedLookId!.Value;
            editor.AddHiddenArea(new PictureRect(0.6, 0.1, 0.2, 0.1));
            var hidden = editor.SelectedLookId!.Value;
            editor.AddZoom(new PictureRect(0.2, 0.2, 0.4, 0.4));
            var zoom = editor.SelectedLookId!.Value;
            editor.DeselectLookCommand.Execute(null);

            (Guid Id, EditorToolTab Page)[] owners =
            [
                (caption, EditorToolTab.Text), (headline, EditorToolTab.Text), (card, EditorToolTab.Text),
                (arrow, EditorToolTab.Picture), (box, EditorToolTab.Picture), (hidden, EditorToolTab.Picture), (zoom, EditorToolTab.Picture),
            ];
            foreach (var (id, page) in owners)
            {
                // Clicked on the picture, with Tools put away on another page: it opens on the owner.
                editor.ShowToolTabCommand.Execute(EditorToolTab.Sound);
                editor.ToggleToolsCommand.Execute(null);
                Assert.False(editor.ShowChangesPanel);
                editor.SelectLook(id);
                Assert.Equal((page, true, page), (editor.SelectedToolTab, editor.ShowChangesPanel, editor.SelectedLookTab!.Value));
                Assert.Equal(page == EditorToolTab.Text, editor.HasSelectedCaption);
                Assert.Equal(page == EditorToolTab.Picture, editor.HasSelectedPictureLook);
                Assert.True(editor.ShowSelectedLookStrip);
                Assert.NotEmpty(editor.SelectedLookHintText);

                // Clicked again after turning to another page, it comes back to its own.
                editor.ShowToolTabCommand.Execute(EditorToolTab.Effects);
                editor.SelectLook(id);
                Assert.Equal(page, editor.SelectedToolTab);

                // Clicked in Changes: the same page, not the list.
                editor.DeselectLookCommand.Execute(null);
                editor.ShowChangesCommand.Execute(null);
                editor.JumpToChangeCommand.Execute(editor.Changes.Single(change => change.LookId == id));
                Assert.Equal((id, page), (editor.SelectedLookId!.Value, editor.SelectedToolTab));

                // Done leaves the page where it is, back to its tools for new things.
                editor.DeselectLookCommand.Execute(null);
                Assert.Equal((page, false, false), (editor.SelectedToolTab, editor.HasSelectedLook, editor.ShowSelectedLookStrip));
                Assert.Null(editor.SelectedLookTab);
            }

            // A click on the bare picture selects nothing and turns no page.
            editor.ShowToolTabCommand.Execute(EditorToolTab.Sound);
            editor.SelectLook(null);
            Assert.Equal(EditorToolTab.Sound, editor.SelectedToolTab);

            // Each card says what it is.
            editor.SelectLook(caption);
            Assert.Equal("Caption", editor.SelectedCaptionTitle);
            editor.SelectLook(headline);
            Assert.Equal("Headline", editor.SelectedCaptionTitle);
            editor.SelectLook(card);
            Assert.Equal("Title or end card", editor.SelectedCaptionTitle);
            editor.SelectLook(box);
            Assert.Equal("Box selected", editor.SelectedLookHintText);
        });
}
