using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>Caption styles chosen in the Text tab: a lower third with its name and role, coloured and outlined, listed by its style and undone.</summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task Text_InAStyle_IsAddedWithItsColourAndOutline_AndListedByItsStyleAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        Assert.Equal(6, editor.CaptionStyleChoices.Count);
        Assert.False(editor.NewStyleHasSecondLine);

        editor.NewCaptionStyle = editor.CaptionStyleChoices.First(choice => choice.Value == CaptionCard.LowerThird);
        Assert.True(editor.NewStyleHasSecondLine);
        Assert.Contains("name", editor.NewCaptionPlaceholder, StringComparison.Ordinal);
        editor.NewCaptionText = "Alex Morgan";
        editor.NewCaptionSubtitle = "Founder";
        editor.NewCaptionColor = editor.CaptionColorChoices.First(choice => choice.Value == CaptionColor.Yellow);
        editor.NewCaptionOutlined = true;
        editor.AddCaptionCommand.Execute(null);

        var caption = Assert.Single(editor.Captions);
        Assert.Equal((CaptionCard.LowerThird, "Founder", CaptionColor.Yellow, true), (caption.Card, caption.Subtitle, caption.Color, caption.Outlined));
        Assert.Equal("Lower third “Alex Morgan”", Assert.Single(editor.Changes).Title);

        // A label has no second line: whatever was typed for one is not kept.
        editor.NewCaptionStyle = editor.CaptionStyleChoices.First(choice => choice.Value == CaptionCard.Label);
        Assert.False(editor.NewStyleHasSecondLine);
        editor.NewCaptionText = "New";
        editor.NewCaptionSubtitle = "ignored";
        editor.AddCaptionCommand.Execute(null);
        Assert.Equal(string.Empty, editor.Captions.Single(item => item.Card == CaptionCard.Label).Subtitle);

        editor.UndoCommand.Execute(null);
        editor.UndoCommand.Execute(null);
        Assert.Empty(editor.Captions);
    });
}
