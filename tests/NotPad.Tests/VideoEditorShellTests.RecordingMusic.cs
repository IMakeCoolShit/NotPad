using NotPad.Core;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Music on a .nxrec, which has no sound of its own: once added, the recording plays from its working video with the
/// music under it, and Export writes an MP4 of the same length, with the music in it.
/// </summary>
public sealed partial class VideoEditorShellTests
{
    [Fact]
    public Task Nxrec_Music_PlaysFromTheWorkingVideo_AndExportsAnMp4WithItsSoundAsync()
    {
        ScriptedDialogs dialogs = new();
        return HeadlessShell.RunAsync(
            async (_, viewModel, services) =>
            {
                if (TestFfmpeg.Path == null)
                {
                    return;
                }

                var noteId = await ActiveNoteAsync(viewModel);
                var original = await AddNxrecAsync(services, noteId);
                await viewModel.Attachments.LoadAsync(noteId, CancellationToken.None);
                var (window, editor) = await OpenFromTileAsync(viewModel, original.Id);
                Assert.True(editor.CanAddMusic);
                Assert.False(editor.IsVideoSource);

                var song = Path.Combine(TestFfmpeg.CreateScratchDirectory(), "song.mp4");
                await TestFfmpeg.MakeClipAsync(song, 3, 64, 48, 10, withAudio: true, fragmented: false, CancellationToken.None);
                dialogs.OpenFilesAnswer = [song];
                await editor.AddMusicCommand.ExecuteAsync(null);
                Assert.True(editor.HasMusic);
                Assert.True(editor.IsVideoSource);

                // The recording now plays from its working video, an MP4 with sound.
                await HeadlessShell.SettleUntilAsync(() => editor.CanAddVoice);

                editor.SaveCommand.Execute(null);
                await HeadlessShell.SettleUntilAsync(() => editor.HasExported && viewModel.Attachments.Items.Count == 2);
                var saved = Assert.Single(await services.Attachments.ListAsync(noteId), attachment => attachment.Id != original.Id);
                Assert.Equal(AppConstants.MP4_CONTENT_TYPE, saved.ContentType);
                var probe = await Mp4Probe.ProbeSoundAsync(TestFfmpeg.Path, services.FileStore.GetFullPath(saved.FileName), services.Log, CancellationToken.None);
                Assert.True(probe.HasAudio);
                Assert.InRange(probe.DurationMs ?? 0, DURATION_MS - 150, DURATION_MS + 150);
                window.Close();
            },
            dialogs);
    }
}
