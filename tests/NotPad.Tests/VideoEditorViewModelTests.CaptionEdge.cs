using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>Outline and Shadow for the selected caption in the Text tab: each applied at once, on its own, one undo step.</summary>
public sealed partial class VideoEditorViewModelTests
{
    [Fact]
    public Task SelectedCaption_OutlineAndShadow_ApplyAtOnce_EachOnItsOwn_AndUndoAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.NewCaptionText = "Ship it";
        editor.AddCaptionCommand.Execute(null);
        var id = Assert.Single(editor.Captions).Id;
        editor.SelectedLookId = id;
        Assert.True(editor.CanOutlineSelectedCaption);
        Assert.True(editor.CanShadowSelectedCaption);
        Assert.False(editor.SelectedCaptionOutlined);
        Assert.False(editor.SelectedCaptionShadow);

        editor.SelectedCaptionOutlined = true;
        Assert.Equal((true, false), (Assert.Single(editor.Captions).Outlined, Assert.Single(editor.Captions).CastsShadow));
        Assert.Contains(VideoEditorViewModel.OUTLINE_ON_TITLE, editor.UndoToolTip, StringComparison.Ordinal);

        editor.SelectedCaptionShadow = true;
        Assert.Equal((true, true), (Assert.Single(editor.Captions).Outlined, Assert.Single(editor.Captions).CastsShadow));
        Assert.True(editor.SelectedCaptionShadow);

        editor.UndoCommand.Execute(null);
        Assert.False(editor.SelectedCaptionShadow);
        Assert.True(editor.SelectedCaptionOutlined);
        editor.UndoCommand.Execute(null);
        Assert.False(editor.SelectedCaptionOutlined);
        Assert.Equal(id, Assert.Single(editor.Captions).Id);
    });

    [Fact]
    public Task SelectedCaption_ColourAndFont_SayWhatChangedInTheUndoToolTipAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.NewCaptionText = "Ship it";
        editor.AddCaptionCommand.Execute(null);
        editor.SelectedLookId = Assert.Single(editor.Captions).Id;

        editor.SelectedCaptionColorChoice = editor.CaptionColorChoices[^1];
        Assert.Contains(VideoEditorViewModel.TEXT_COLOUR_TITLE, editor.UndoToolTip, StringComparison.Ordinal);
        editor.SelectedCaptionFontChoice = editor.CaptionFontChoices[^1];
        Assert.Contains(VideoEditorViewModel.TEXT_FONT_TITLE, editor.UndoToolTip, StringComparison.Ordinal);
    });

    [Fact]
    public Task SelectedCaption_InAStyleWithItsOwnPanel_OffersShadowNotOutline_AndACardNeitherAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.NewCaptionStyle = editor.CaptionStyleChoices.First(choice => choice.Value == CaptionCard.LowerThird);
        editor.NewCaptionText = "Alex Morgan";
        editor.AddCaptionCommand.Execute(null);
        editor.SelectedLookId = Assert.Single(editor.Captions).Id;

        Assert.False(editor.CanOutlineSelectedCaption);
        editor.SelectedCaptionOutlined = true;
        Assert.False(Assert.Single(editor.Captions).Outlined);

        Assert.True(editor.CanShadowSelectedCaption);
        editor.SelectedCaptionShadow = true;
        Assert.True(Assert.Single(editor.Captions).CastsShadow);

        editor.AddTitleCardCommand.Execute(null);
        editor.SelectedLookId = editor.Captions.Single(caption => caption.IsCard).Id;
        Assert.False(editor.CanShadowSelectedCaption);
        Assert.False(editor.CanOutlineSelectedCaption);
    });
}
