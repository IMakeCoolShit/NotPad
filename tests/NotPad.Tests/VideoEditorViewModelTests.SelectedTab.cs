using NotPad.Core.Recording.Editing;
using NotPad.ViewModels.Inspector;
using NotPad.ViewModels.Media;
using Xunit;

namespace NotPad.Tests;

/// <summary>Whatever is picked on the picture or in Changes shows its settings in the Inspector.</summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task SelectingSomething_ShowsItInTheInspector_FromThePictureOrChangesAsync() => RunAsync(
        async (editor, _) =>
        {
            await LoadAsync(editor);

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

            (Guid Id, InspectorSubject Subject)[] owners =
            [
                (caption, InspectorSubject.Text), (headline, InspectorSubject.Text), (card, InspectorSubject.Text),
                (arrow, InspectorSubject.Drawing), (box, InspectorSubject.Drawing), (hidden, InspectorSubject.HiddenArea), (zoom, InspectorSubject.Zoom),
            ];
            foreach (var (id, subject) in owners)
            {
                // Clicked on the picture: the Inspector shows it, on its first page, with its settings.
                editor.SelectLook(id);
                Assert.Equal(subject, editor.Inspector.Subject);
                Assert.Equal(subject == InspectorSubject.Text, editor.Inspector.ShowsText);
                Assert.Equal(subject != InspectorSubject.Text, editor.Inspector.ShowsEffect);
                Assert.Equal(subject == InspectorSubject.Text, editor.HasSelectedCaption);
                Assert.Equal(subject != InspectorSubject.Text, editor.HasSelectedPictureLook);
                Assert.True(editor.ShowSelectedLookStrip);
                Assert.NotEmpty(editor.SelectedLookHintText);

                // Clicked in Changes: the same, and the Changes page stays where it is.
                editor.DeselectLookCommand.Execute(null);
                Assert.Equal(InspectorSubject.Project, editor.Inspector.Subject);
                editor.ShowChangesCommand.Execute(null);
                editor.JumpToChangeCommand.Execute(editor.Changes.Single(change => change.LookId == id));
                Assert.Equal((id, subject), (editor.SelectedLookId!.Value, editor.Inspector.Subject));
                Assert.Equal(MediaTab.Changes, editor.Media.SelectedTab);

                // Done lets go: the whole video's settings show again.
                editor.DeselectLookCommand.Execute(null);
                Assert.Equal((InspectorSubject.Project, false, false), (editor.Inspector.Subject, editor.HasSelectedLook, editor.ShowSelectedLookStrip));
            }

            // A click on the bare picture selects nothing.
            editor.SelectLook(null);
            Assert.Equal(InspectorSubject.Project, editor.Inspector.Subject);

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
