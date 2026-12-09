using NotPad.Core.Recording.Editing;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// The Export dialog's Name box: filled with the usual name, checked as it is typed, numbered when the note already has
/// the name, used by the save, and kept with the edit.
/// </summary>
public sealed partial class VideoEditorViewModelTests
{
    private const string TYPED_NAME = "Launch ad";

    [Fact]
    public Task ExportName_FilledWithTheEditedName_AndTheSaveUsesWhatIsTypedAsync() => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Mark(editor, 0, 1000);
        editor.CutSelectionCommand.Execute(null);

        editor.OpenExportCommand.Execute(null);
        Assert.Equal(SOURCE_NAME + " (edited)", editor.ExportName);
        Assert.False(editor.HasExportNameError);
        Assert.False(editor.HasExportNameNotice);

        editor.ExportName = "  " + TYPED_NAME + " ";
        Assert.True(editor.SaveCommand.CanExecute(null));
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal(TYPED_NAME, Assert.Single(service.Saves).Name);
    });

    [Theory]
    [InlineData("", VideoEditorViewModel.EXPORT_NAME_EMPTY_MESSAGE)]
    [InlineData("   ", VideoEditorViewModel.EXPORT_NAME_EMPTY_MESSAGE)]
    [InlineData("ad/final", VideoEditorViewModel.EXPORT_NAME_CHARACTERS_MESSAGE)]
    [InlineData("what?", VideoEditorViewModel.EXPORT_NAME_CHARACTERS_MESSAGE)]
    [InlineData("a\tb", VideoEditorViewModel.EXPORT_NAME_CHARACTERS_MESSAGE)]
    public Task ExportName_ThatCannotBeUsed_SaysWhyInPlainWords_AndExportWaitsAsync(string typed, string message) => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Mark(editor, 0, 1000);
        editor.CutSelectionCommand.Execute(null);
        editor.OpenExportCommand.Execute(null);

        editor.ExportName = typed;

        Assert.True(editor.HasExportNameError);
        Assert.Equal(message, editor.ExportNameError);
        Assert.False(editor.CanSave);
        Assert.False(editor.SaveCommand.CanExecute(null));
        Assert.Equal(message, editor.SaveToolTip);

        editor.ExportName = TYPED_NAME;
        Assert.False(editor.HasExportNameError);
        Assert.True(editor.SaveCommand.CanExecute(null));
        Assert.Empty(service.Saves);
    });

    [Fact]
    public Task ExportName_TheNoteAlreadyHas_SaysItWillBeNumbered_AndIsAsync() => RunAsync(
        async (editor, service) =>
        {
            await LoadAsync(editor);
            Mark(editor, 0, 1000);
            editor.CutSelectionCommand.Execute(null);
            editor.OpenExportCommand.Execute(null);

            editor.ExportName = TYPED_NAME;

            Assert.True(editor.HasExportNameNotice);
            Assert.Contains("“" + TYPED_NAME + " (2)”", editor.ExportNameNotice, StringComparison.Ordinal);
            Assert.True(editor.CanSave);
            await editor.SaveCommand.ExecuteAsync(null);
            Assert.Equal(TYPED_NAME + " (2)", Assert.Single(service.Saves).Name);
        },
        existingNames: [SOURCE_NAME, TYPED_NAME]);

    [Fact]
    public Task ExportName_Typed_IsKeptWithTheEdit_AndComesBackWhenReopenedAsync() => RunAsync(async (editor, service) =>
    {
        service.KeptEdit = EditDecisionList.Whole(DURATION_MS).Cut(500, 900);
        service.KeptExportName = "Ad v2";
        await LoadAsync(editor);

        editor.OpenExportCommand.Execute(null);
        Assert.Equal("Ad v2", editor.ExportName);

        editor.ExportName = "Ad v3";
        service.Time.Advance(TimeSpan.FromSeconds(1));
        await TestWait.UntilAsync(() => service.Kept.Count > 0 && service.Kept[^1].ExportName == "Ad v3");
        Assert.True(service.Kept[^1].Edits.IsSameEdit(editor.Edits!));
    });

    [Fact]
    public void FreeName_NumbersATakenName_BeforeItsEnding()
    {
        Assert.Equal("Ad", RecordingEditService.FreeName("Ad", ["Other"]));
        Assert.Equal("Ad (2)", RecordingEditService.FreeName("Ad", ["ad"]));
        Assert.Equal("Ad (3).mp4", RecordingEditService.FreeName("Ad.mp4", ["Ad.mp4", "Ad (2).mp4"]));
    }

    [Theory]
    [InlineData(TYPED_NAME + ".mp4")]
    [InlineData(TYPED_NAME + " .MP4 ")]
    [InlineData(TYPED_NAME + ".nxrec")]
    public Task ExportName_TypedWithAVideosEnding_IsSavedWithoutItTwiceAsync(string typed) => RunAsync(async (editor, service) =>
    {
        await LoadAsync(editor);
        Mark(editor, 0, 1000);
        editor.CutSelectionCommand.Execute(null);
        editor.OpenExportCommand.Execute(null);

        editor.ExportName = typed;
        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal(TYPED_NAME, Assert.Single(service.Saves).Name);
    });

    [Fact]
    public Task ExportName_ARecordingWithClips_IsCheckedAsTheMp4ItIsSavedAs_NotAsANxrecAsync() => RunAsync(
        async (editor, service) =>
        {
            service.KeptEdit = EditDecisionList.Whole(DURATION_MS);
            service.HoldClip = new TaskCompletionSource();
            service.HoldClip.SetResult();
            await LoadAsync(editor);
            await editor.AddClipFromPathAsync("one.mp4");
            Assert.Single(editor.Edits!.Clips);

            // Filled in: "Demo (edited).mp4" is taken, so the box offers the next free name, which is saved as an .mp4.
            editor.OpenExportCommand.Execute(null);
            Assert.Equal("Demo (edited 2)", editor.ExportName);

            // Typed: the notice numbers it against the .mp4 already there.
            editor.ExportName = "Ad";
            Assert.Contains("“Ad (2).mp4”", editor.ExportNameNotice, StringComparison.Ordinal);
            await editor.SaveCommand.ExecuteAsync(null);
            Assert.Equal("Ad (2).mp4", Assert.Single(service.Saves).Name);
        },
        existingNames: ["Demo.nxrec", "Demo (edited).mp4", "Ad.mp4"],
        sourceName: "Demo.nxrec");

    [Fact]
    public Task ExportName_OnlyAnEnding_IsNoNameAsync() => RunAsync(async (editor, _) =>
    {
        await LoadAsync(editor);
        editor.OpenExportCommand.Execute(null);

        editor.ExportName = ".mp4";

        Assert.Equal(VideoEditorViewModel.EXPORT_NAME_EMPTY_MESSAGE, editor.ExportNameError);
    });
}
